using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>The recheck of a PR and the PR checks that listen to the watch's reads.</summary>
    private static void AddPrChecks(WebApplicationBuilder builder, LogWriter logWriter)
    {
        builder.Services.AddSingleton(services =>
        {
            var recheck = ActivatorUtilities.CreateInstance<PrRecheck>(services);
            recheck.Fleet = services.GetRequiredService<FlightCommander>().Fleet;
            recheck.Error = logWriter;
            return recheck;
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<PrRecheck>());
        // The review of every open PR head in a repo set to open-prs (#270): it listens to the watch's reads like the recheck.
        builder.Services.AddSingleton(services =>
        {
            var open = ActivatorUtilities.CreateInstance<OpenPrReviews>(services);
            (open.Fleet, open.Machine, open.Error) = (services.GetRequiredService<FlightCommander>().Fleet, services.GetRequiredService<NodeOptions>().Machine, logWriter);
            return open;
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<OpenPrReviews>());
        // A failed check is run again once before the node sends a leg round on it.
        builder.Services.AddSingleton(services =>
        {
            var checks = ActivatorUtilities.CreateInstance<PrChecks>(services);
            checks.RerunFirst = true;
            checks.WatchtowerLive = () => services.GetRequiredService<Watchtower>().IsLive();
            checks.Recheck = services.GetRequiredService<PrRecheck>();
            checks.Investigations = services.GetRequiredService<FailureInvestigations>();
            checks.Alerts = services.GetRequiredService<FailureAlerts>();
            checks.Error = logWriter;
            checks.Git = services.GetRequiredService<IGit>();
            return checks;
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<PrChecks>());
    }
}
