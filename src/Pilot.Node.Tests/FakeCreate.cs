using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Tests;

/// <summary>
/// What a test's stand-in for create-flight answers, with the flight's row put as the real command puts it: the tower's alert names a
/// flight only while the node has its row (pilot #2151).
/// </summary>
internal static class FakeCreate
{
    public static CommandResult Flight(NodeState state, CommandRequest command, string code)
    {
        var path = command.Target[Verbs.RepoTargetPrefix.Length..];
        var issue = int.Parse(command.Args[0], CultureInfo.InvariantCulture);
        state.PutFlight(new FlightRow
        {
            Code = code, Repo = Path.GetFileName(path), RepoPath = path, Issue = issue, Branch = $"flight/{code.ToLowerInvariant()}",
            Worktree = Path.Combine(path, ".claude", "worktrees", code), Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow,
        });
        return new CommandResult { Seq = 0, Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true, Made = code };
    }
}
