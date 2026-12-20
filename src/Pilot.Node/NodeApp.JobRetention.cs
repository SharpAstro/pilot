using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>Ended jobs and closed cards older than forget-ended-after leave the live state in batches, off the start path (#2038).</summary>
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
    }
}
