using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>The repos: the catalog, the watches on them and on their PRs, the sync and the commander.</summary>
    private static void AddRepos(WebApplicationBuilder builder, NodeOptions options, LogWriter logWriter)
    {
        builder.Services.AddSingleton<RepoCatalog>();
        builder.Services.AddSingleton(services => new RepoWatch(
            services.GetRequiredService<NodeState>(), services.GetRequiredService<RepoCatalog>(), services.GetRequiredService<Planes>(),
            services.GetRequiredService<IGitHub>(), services.GetRequiredService<TimeProvider>()) { Machine = options.Machine, IssuesOff = services.GetRequiredService<IssuesOff>(), Error = logWriter,
            // The peers' reads of a repo's GitHub half, taken when a peer is its reader (#1503); the fleet is looked up when a pass asks, as the commander is built after this watch.
            Fleet = () => services.GetRequiredService<FlightCommander>().Fleet, Held = services.GetRequiredService<PeerPullRequests>() });
        builder.Services.AddHostedService(services => services.GetRequiredService<RepoWatch>());
        builder.Services.AddSingleton(services =>
        {
            var models = services.GetRequiredService<RoleModels>();
            return new PeerPullRequests(() => services.GetRequiredService<FlightCommander>().Fleet, services.GetRequiredService<TimeProvider>(), () => services.GetRequiredService<PageViews>().Count(ClientPages.PullRequests) > 0 ? PullRequestWatch.DefaultInterval : models.PrWatchIdle, services.GetRequiredService<PeerPresence>().IsAway) { Error = logWriter };
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<PeerPullRequests>());
        // The mirror rows of a session's run on another node (pilot #229), followed on the peer that runs each job.
        builder.Services.AddSingleton(services => new RemoteJobs(services.GetRequiredService<NodeState>(), services.GetRequiredService<JobRunner>(),
            () => services.GetRequiredService<FlightCommander>().Fleet, services.GetRequiredService<TimeProvider>(), services.GetRequiredService<PeerPresence>().IsAway) { Error = logWriter });
        builder.Services.AddHostedService(services => services.GetRequiredService<RemoteJobs>());
        builder.Services.AddSingleton(services =>
        {
            var models = services.GetRequiredService<RoleModels>();
            var watch = new PullRequestWatch(services.GetRequiredService<NodeState>(), services.GetRequiredService<RepoCatalog>(), services.GetRequiredService<IGitHub>(), services.GetRequiredService<TimeProvider>())
            {
                Budget = NodeTraffic.Shared.GhBudget, Views = services.GetRequiredService<PageViews>(),
                Machine = options.Machine,
                Heads = new PrHeadsFile(PrHeadsFile.FileIn(options.DataFolder)) { Machine = options.Machine },
                Fleet = services.GetRequiredService<FlightCommander>().Fleet,
                Held = services.GetRequiredService<PeerPullRequests>(),
                Idle = () => models.PrWatchIdle,
                FlyingInterval = services.GetRequiredService<RepoWatch>().Interval,
            };
            watch.Error = logWriter;
            // A saved pr-watch-idle counts at once, also for a wait already running.
            models.Applied += watch.PaceChanged;
            return watch;
        });
        // The recheck and the open-PR reviews listen to the watch's reads: it is built before the watch can make its first.
        builder.Services.AddHostedService(services =>
        {
            services.GetRequiredService<PrRecheck>();
            services.GetRequiredService<OpenPrReviews>();
            return services.GetRequiredService<PullRequestWatch>();
        });
        builder.Services.AddSingleton(services =>
        {
            var sync = ActivatorUtilities.CreateInstance<RepoSync>(services);
            sync.Error = logWriter;
            var jobs = services.GetRequiredService<JobRunner>();
            sync.Seed = new BuildSeed(services.GetRequiredService<IGit>(), () => jobs.BuildCache, jobs.QueueSeed) { Error = logWriter };
            return sync;
        });
        builder.Services.AddSingleton<RepoCommander>();
        // setup-repo: the labels, field and milestone of a repo and the machine's setup checks, one outcome per item; the checks are read again after it.
        builder.Services.AddSingleton(services => new RepoSetupCommand(
            services.GetRequiredService<NodeState>(), services.GetRequiredService<Planes>(), services.GetRequiredService<RepoCatalog>(),
            services.GetRequiredService<RepoWatch>(), services.GetRequiredService<IGitHub>(), services.GetRequiredService<NodeSetup>())
        {
            RefreshChecks = ct => services.GetRequiredService<NodeSettingsCommands>().RefreshChecksAsync(ct),
        });
    }
}
