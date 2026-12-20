using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>Ended jobs older than forget-ended-after leave the live state in batches, off the start path (#2038).</summary>
    private static void AddJobRetention(WebApplicationBuilder builder) =>
        builder.Services.AddHostedService(services => new JobRetentionSweep(services.GetRequiredService<NodeState>(), services.GetRequiredService<TimeProvider>())
        {
            After = () => services.GetRequiredService<RoleModels>().ForgetEndedAfter,
            Error = services.GetRequiredService<LogWriter>(),
        });
}
