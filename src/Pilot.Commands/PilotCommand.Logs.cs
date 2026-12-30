using System.CommandLine;
using Pilot.Contracts;

namespace Pilot.Commands;

public static partial class PilotCommand
{
    private sealed partial class BuildContext
    {
        // logs: the GUI's and the node's rolling logs. This machine's are read from its files, with no node needed, as neither writes to stderr; another node's through its own route (#2023).
        private Command LogsCommand()
        {
            var which = new Argument<string?>("which") { Description = "gui or node; both when left out", Arity = ArgumentArity.ZeroOrOne };
            which.AcceptOnlyFromAmong([.. NodeLogs.Names]);
            var tail = new Option<int>("--tail") { Description = "How many of the last lines of each log to print, taken from its rolled file too when the current one is short", DefaultValueFactory = _ => NodeLogs.DefaultTail };
            var logs = new Command("logs", "The last lines of a node's logs/gui.log and logs/node.log, this machine's or with --node another's, each under the node's name and the log's path") { Arguments = { which }, Options = { tail } };
            return Action(logs, async (p, client, ct) =>
            {
                var lines = p.GetValue(tail);
                if (lines < 1)
                {
                    throw new UsageException("--tail takes a number of lines, 1 or more");
                }
                var named = p.GetValue(which);
                string machine;
                LogTail[] read;
                if (!client.IsRemote)
                {
                    machine = NodeTargets.OwnName(await ThisNodeAsync(ct));
                    read = await LogTail.ReadAsync(named is null ? NodeLogs.Names : [named], lines, RollingLog.Folder, ct);
                }
                else
                {
                    var answer = await client.GetLogsAsync(named, lines, ct);
                    if (answer is not { Success: true, Response: { } theirs })
                    {
                        await output.WriteLineAsync($"refused: {await ReadRefusalAsync(p, client, answer, ct, routeMayBeMissing: true)}");
                        return 1;
                    }
                    (machine, read) = (theirs.Machine, theirs.Logs);
                }
                var first = true;
                foreach (var log in read)
                {
                    if (!first)
                    {
                        await output.WriteLineAsync();
                    }
                    first = false;
                    if (!log.Exists)
                    {
                        await output.WriteLineAsync($"no {log.Name} log yet on {machine} at {log.Path}");
                        continue;
                    }
                    await output.WriteLineAsync($"== {machine} {log.Name}: {log.Path} ==");
                    foreach (var line in log.Lines)
                    {
                        await output.WriteLineAsync(line);
                    }
                }
                return 0;
            }, worksWithoutNode: true);
        }
    }
}
