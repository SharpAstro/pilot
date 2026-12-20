using Pilot.Node.Flights;
using Pilot.Node.Sessions;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>The Stop hook's gate, with the node's own open-PR predicate wired lazily so no service cycle forms (pilot #2024).</summary>
    private static void AddStopGate(WebApplicationBuilder builder) =>
        builder.Services.AddSingleton(services => new StopGate(services.GetRequiredService<NodeState>(), services.GetRequiredService<Planes>(),
            services.GetService<TimeProvider>(), services.GetService<BackgroundTaskBook>())
        {
            OpensPrItself = code => services.GetRequiredService<LegCommander>().OpensPrItself(code),
        });
}
