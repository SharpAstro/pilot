using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>The script review (#224): the reviewer, the gate in front of every job a session hands the node, and the reviewed leg check runner.</summary>
    private static void AddScriptReview(WebApplicationBuilder builder, NodeOptions options, LogWriter logWriter)
    {
        builder.Services.AddSingleton(new ScriptReviewCache(ScriptReviewCache.FileIn(options.DataFolder)));
        builder.Services.AddSingleton<IShellSyntax, ProcessShellSyntax>();
        builder.Services.AddSingleton<IScriptModel, ClaudeScriptModel>();
        builder.Services.AddSingleton(services => new ScriptBlobDecoder(new ProcessXzReader(services.GetRequiredService<TimeProvider>()), services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(services => new ScriptCardDecoder(services.GetRequiredService<ScriptBlobDecoder>(), services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<IScriptReviewer>(services => new ClaudeScriptReviewer(
            services.GetRequiredService<IShellSyntax>(), services.GetRequiredService<IScriptModel>(), services.GetRequiredService<ScriptReviewCache>(),
            services.GetRequiredService<TimeProvider>(), Pilot.Node.Sessions.NodeFolders.ScriptReview(options.DataFolder),
            services.GetRequiredService<ScriptBlobDecoder>())
        {
            Ledger = services.GetRequiredService<SpendLedger>(),
            Log = line => logWriter.WriteLine(line),
        });
        builder.Services.AddSingleton(services => new ScriptGate(services.GetRequiredService<NodeState>(), services.GetRequiredService<IScriptReviewer>(), services.GetRequiredService<ScriptReviewCache>(),
            services.GetRequiredService<SessionTrackerOptions>().Profile));
        builder.Services.AddSingleton(services => new ScriptOverrule(services.GetRequiredService<NodeState>(), services.GetRequiredService<ScriptReviewCache>(),
            services.GetRequiredService<TimeProvider>(), services));
        // Every LegCommander call site (Finish, Stale, Unrelated) reviews the line it runs, in place of the bare JobCheckRunner.
        builder.Services.AddSingleton<ICheckRunner>(services => new ReviewedCheckRunner(new JobCheckRunner(services.GetRequiredService<JobRunner>()), services.GetRequiredService<ScriptGate>(), services.GetRequiredService<MergeGuard.GitQuery>(), services.GetRequiredService<SearchPlaces>()));
    }
}
