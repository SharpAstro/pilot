using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>
    /// What the node keeps for a session alone, its transcript reader, its MCP server and the shell lines heard from it, goes when its row ends or is forgotten (#2038).
    /// One method for the node's wiring and SessionHoldersBoundTests, so dropping either call fails that test.
    /// </summary>
    internal static Action<SessionRow> SessionGoneOf(Pilot.Node.Sessions.TranscriptBook book, McpHttp http, ShellLines lines) => row =>
    {
        book.Forget(row.SessionId);
        lines.Drop(row.SessionId);
        http.Sweep();
    };

    /// <summary>Ended jobs, closed cards and closed PR reviews older than forget-ended-after leave the live state in batches, off the start path (#2038, #2280).</summary>
    private static void AddJobRetention(WebApplicationBuilder builder, NodeOptions options)
    {
        builder.Services.AddHostedService(services =>
        {
            var state = services.GetRequiredService<NodeState>();
            // The kept cards sit beside the kept jobs in the data folder; set as the host starts, before any command asks for one.
            state.CardRecords ??= new CardRecords(options.DataFolder) { Error = services.GetRequiredService<LogWriter>() };
            return new CardRetentionSweep(state, services.GetRequiredService<TimeProvider>())
            {
                After = () => services.GetRequiredService<RoleModels>().ForgetEndedAfter,
                Error = services.GetRequiredService<LogWriter>(),
            };
        });
        builder.Services.AddHostedService(services => new JobRetentionSweep(services.GetRequiredService<NodeState>(), services.GetRequiredService<TimeProvider>())
        {
            After = () => services.GetRequiredService<RoleModels>().ForgetEndedAfter,
            Error = services.GetRequiredService<LogWriter>(),
        });
        builder.Services.AddHostedService(services => new PrReviewRetentionSweep(services.GetRequiredService<NodeState>(), services.GetRequiredService<TimeProvider>())
        {
            After = () => services.GetRequiredService<RoleModels>().ForgetEndedAfter,
            Error = services.GetRequiredService<LogWriter>(),
        });
    }
}
