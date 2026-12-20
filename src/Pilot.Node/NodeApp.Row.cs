using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>The node's own row, as the publisher reads it each tick; a method of its own so a test reads the mapping the node really uses.</summary>
    internal static NodeRow OwnRow(IServiceProvider services)
    {
        var state = services.GetRequiredService<NodeState>();
        var models = services.GetRequiredService<RoleModels>();
        return new NodeRow
        {
            Maintenance = models.Maintenance, Autopilot = models.Autopilot,
            AcceptsFleetFlights = models.AcceptsFleetFlights, Labels = NodeLabels.Say(models.Labels), Taints = NodeLabels.Say(models.Taints),
            Account = state.Usage()?.Account,
            CanRunGui = services.GetRequiredService<JobRunner>().GuiWhy() is null,
            GuiReason = services.GetRequiredService<JobRunner>().GuiWhy(),
            ArchivedFlights = state.ArchivedFlightCount(), IdeasRead = state.IdeasRead,
            Watchtower = services.GetRequiredService<Watchtower>().Health(),
            Reboot = services.GetRequiredService<RebootPrep>().Row(),
            Tunnels = services.GetService<SshTunnels>()?.Rows(),
        };
    }
}
