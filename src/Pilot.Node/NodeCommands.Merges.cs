using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;

namespace Pilot.Node;

public sealed partial class NodeCommands
{
    /// <summary>
    /// Why the merge guard refuses a <c>run</c>, null to let it go on. A job runs with everything a session's own shell has, so what a node session hands over is read as the hook reads its shell calls
    /// (<see cref="MergeGuard.DecideJob"/>): the line and that of a <c>--restart-if</c>, before they are reviewed, handed to another node or queued. What the person runs, and what their own sessions run, is not read.
    /// </summary>
    private async Task<string?> MergeOfRunAsync(CommandRequest command)
    {
        var args = command.Args ?? [];
        // A run for another node is read here, by the node that knows whose it is. The folder and the shell are the other machine's: the folder's form says which shell, and this machine's git has no answer about it.
        var elsewhere = args is [Verbs.PeerArg, _, ..];
        if (ScriptGate.TargetsOf(elsewhere ? args[2..] : args) is not var (line, restartIf, cwd))
        {
            return null;
        }
        foreach (var handed in restartIf is null ? new[] { line } : [line, restartIf])
        {
            if (await MergeOfLineAsync(command, handed, cwd, elsewhere) is { } why)
            {
                return why;
            }
        }
        return null;
    }

    /// <summary><see cref="MergeOfRunAsync"/> for one <paramref name="line"/> that runs in <paramref name="folder"/>.</summary>
    private async Task<string?> MergeOfLineAsync(CommandRequest command, string line, string folder, bool elsewhere = false)
    {
        if (!FromNodeSession(command, folder))
        {
            return null;
        }
        MergeGuard.GitQuery? git = elsewhere ? (_, _) => null : services.GetService<MergeGuard.GitQuery>();
        bool? windows = elsewhere ? !folder.StartsWith('/') : null;
        // git answers within its own bound, but it blocks the thread that asks.
        return await Task.Run(() => MergeGuard.DecideJob(line, folder, git, Get<NodeOptions>().Machine, windows));
    }

    /// <summary>
    /// Whether a session that the node started sent <paramref name="command"/>, as the merge guard tells them (<see cref="MergeGuard.Guarded"/>, <see cref="TestGuard.IsNodeSession"/>): the watchtower, whoever it
    /// acts for; a flight's session or an investigator; and any other by its row (its role, its folder, the node's roster). One with no row yet is told by its name, else by the folder of its job.
    /// </summary>
    private bool FromNodeSession(CommandRequest command, string folder)
    {
        if (command.Grant is not null)
        {
            // Another machine's session, which this node has no row of: that machine's node names its own so.
            return command.Agent && ClaudeCli.RoleOf(command.Who) is not null;
        }
        var watchtower = Get<Watchtower>();
        if (command.Who == watchtower.Name)
        {
            return true;
        }
        var kind = Standing.Of(command, state, watchtower.Name, watchtower.ActingForPerson).Kind;
        if (kind != StandingKind.Assistant)
        {
            return kind is StandingKind.FlightSession or StandingKind.Investigator;
        }
        var options = Get<NodeOptions>();
        var id = command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.SessionTargetPrefix.Length..] : null;
        return state.Sessions().FirstOrDefault(s => id is null ? s.Name == command.Who : s.Id == id) is { } row
            ? row.Role is not (SessionRole.AdHoc or SessionRole.Pilot) || MergeGuard.Guarded(row.Cwd, options.WatchtowerFolder) || SessionRoster.Contains(SessionRoster.FileIn(options.DataFolder), row.SessionId)
            : ClaudeCli.RoleOf(command.Who) is not null || MergeGuard.Guarded(folder, options.WatchtowerFolder);
    }
}
