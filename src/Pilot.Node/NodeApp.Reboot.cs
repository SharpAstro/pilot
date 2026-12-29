using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>A reboot made ready (#916): the request, its hold, and what the node reads and puts back as it saves each session.</summary>
    private static void AddRebootPrep(WebApplicationBuilder builder, NodeOptions options)
    {
        // A reboot made ready (#916): maintenance mode, every live session told to save its state, the node collecting the files.
        builder.Services.AddSingleton<RebootHold>();
        builder.Services.AddSingleton(services =>
        {
            var messenger = services.GetRequiredService<SessionMessenger>();
            return new RebootPrep(services.GetRequiredService<NodeState>(), services.GetRequiredService<TimeProvider>(), RebootPrep.FolderIn(options.DataFolder), services.GetRequiredService<RebootHold>())
            {
                Error = services.GetRequiredService<LogWriter>(),
                MaintenanceOn = () => services.GetRequiredService<RoleModels>().Maintenance,
                Lifted = () => services.GetRequiredService<JobRunner>().Pump(),
                Say = async (id, text, ct) => (await messenger.SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(id), Args = [text], Who = "node" }, ct)).Ok,
                // Ended as the node's own stop, without cancelling the jobs the session queued: a queued job stays queued for the session that starts again.
                EndKeepingJobs = async (id, why, ct) => await messenger.StopAsync(new CommandRequest { Verb = Verbs.EndSession, Target = Verbs.SessionTarget(id), Args = [why], Who = Flights.LegWatch.Who }, ct, $"{SessionEndReasons.Watchtower}: {why}"),
                Restore = async (row, file, ct) =>
                {
                    await services.GetRequiredService<LegCommander>().RebootSavedAsync(row, file, ct);
                    await services.GetRequiredService<PrReviews>().RebootSavedAsync(row, file, ct);
                },
                // Jobs run here are let finish within the bound, then stopped and queued again; flights in the air move with their reboot files.
                RunningJobs = () => services.GetRequiredService<JobRunner>().RunningHere(),
                StopJobs = ids => services.GetRequiredService<JobRunner>().StopForReboot(ids),
                MoveFlight = (code, move, ct) => services.GetRequiredService<LegCommander>().RebootMoveAsync(code, move, ct),
                BoundSetting = () => services.GetRequiredService<RoleModels>().RebootBound,
                // The event log read costs; asked at most every two minutes (a boot after the request is a one-way fact once seen).
                BootedAfter = CachedBoot(),
                WorkOf = async (row, ct) => await WorkLeft(services.GetRequiredService<IGit>(), row.Cwd, ct),
                End = async (id, why, ct) => await messenger.EndAsync(new CommandRequest { Verb = Verbs.EndSession, Target = Verbs.SessionTarget(id), Args = [why], Who = Flights.LegWatch.Who }, ct),
                SetMaintenance = on => services.GetRequiredService<NodeSettingsCommands>().Set(new CommandRequest
                    { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [NodeSettings.MaintenanceKey, on ? "on" : "off"], Who = "node" }),
            };
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<RebootPrep>());
    }

    private static Func<DateTimeOffset, DateTimeOffset?> CachedBoot()
    {
        var gate = new object();
        DateTime? asked = null;
        DateTimeOffset? answer = null;
        return after =>
        {
            lock (gate)
            {
                if (answer is null && (asked is null || DateTime.UtcNow - asked >= TimeSpan.FromMinutes(2)))
                {
                    asked = DateTime.UtcNow;
                    answer = MachineBoot.Read(after)?.BootedAt;
                }
                return answer;
            }
        };
    }

    // What a session left in its folder, read with git off every lock: uncommitted changes and commits not on a remote branch. Null when the folder is no
    // checkout, git cannot read it, or nothing is left.
    private static async Task<string?> WorkLeft(Flights.IGit git, string folder, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(folder) || !Flights.Planes.IsCheckout(folder))
        {
            return null;
        }
        var parts = new List<string>();
        var status = await git.RunAsync(["status", "--porcelain"], folder, cancellationToken);
        if (status.Ok && status.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length is > 0 and var files)
        {
            parts.Add($"{files} uncommitted {(files == 1 ? "file" : "files")}");
        }
        var ahead = await git.RunAsync(["rev-list", "--count", "HEAD", "--not", "--remotes"], folder, cancellationToken);
        if (ahead.Ok && int.TryParse(ahead.Output.Trim(), out var commits) && commits > 0)
        {
            parts.Add($"{commits} {(commits == 1 ? "commit" : "commits")} not pushed");
        }
        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }
}
