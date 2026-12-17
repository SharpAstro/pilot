using Pilot.Node.Flights;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>A leg's check on CI where it has room (PIL987): the choice of side, the run and its job row; the job runner answers what it would do here and gets the cancel of a run.</summary>
    private static void AddCiChecks(WebApplicationBuilder builder) =>
        builder.Services.AddSingleton(services =>
        {
            var jobs = services.GetRequiredService<JobRunner>();
            var ci = new CiChecks(services.GetRequiredService<IGitHub>(), services.GetRequiredService<CiKeeper>(), services.GetRequiredService<NodeState>(),
                services.GetRequiredService<TimeProvider>(), new CiChecks.Host(() => jobs.AutoJobs, (command, cwd) => jobs.CheckLimitFor(command, cwd).Slowest, jobs.WouldWaitHere));
            jobs.CancelCi = ci.Cancel;
            return ci;
        });
}
