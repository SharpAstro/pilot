using Pilot.Node.Flights;
using Pilot.Node.Sessions;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>The script review (#224): registered, with no caller yet.</summary>
    private static void AddScriptReview(WebApplicationBuilder builder, NodeOptions options)
    {
        builder.Services.AddSingleton(new ScriptReviewCache(ScriptReviewCache.FileIn(options.DataFolder)));
        builder.Services.AddSingleton<IShellSyntax, ProcessShellSyntax>();
        builder.Services.AddSingleton<IScriptModel, ClaudeScriptModel>();
        builder.Services.AddSingleton<IScriptReviewer>(services => new ClaudeScriptReviewer(
            services.GetRequiredService<IShellSyntax>(), services.GetRequiredService<IScriptModel>(), services.GetRequiredService<ScriptReviewCache>(),
            services.GetRequiredService<TimeProvider>(), Path.Combine(options.DataFolder, "script-review"))
        {
            Ledger = services.GetRequiredService<SpendLedger>(),
        });
    }
}
