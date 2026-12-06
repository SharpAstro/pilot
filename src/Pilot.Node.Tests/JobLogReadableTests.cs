using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A worker told about a job's log is given the command that reads it, which its allow rules cover, not a path outside its plane (#1730).</summary>
public sealed class JobLogReadableTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("logread-").FullName;
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly JobRunner _jobs;
    private readonly List<string> _said = [];

    public JobLogReadableTests()
    {
        _jobs = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), TimeProvider.System)
        {
            Say = (command, _) =>
            {
                _said.Add(command.Args[0]);
                return Task.FromResult(_state.Complete(command, null, way: SayWays.Relayed));
            },
        };
        _state.PutSession(new SessionRow
        {
            Id = "w0000001", SessionId = "w0000001-0000-4000-8000-000000000000", Name = "de1-logread-w1", Kind = SessionKind.Background, Cwd = _root,
            Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 200_000, SpendWeighted = 0, State = SessionState.Idle,
            LastResponseAt = DateTimeOffset.UtcNow.AddHours(-1), StartedAt = DateTimeOffset.UtcNow.AddHours(-2),
        });
    }

    public void Dispose()
    {
        _jobs.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        try
        {
            TestDirs.DeleteTree(_root);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task TheEndMessageNamesTheLogCommandAndThePermissionRulesAllowIt()
    {
        var now = DateTimeOffset.UtcNow;
        var row = new JobRow
        {
            Id = "j1", Command = "echo hi", Cwd = _root, Owner = "w0000001", State = JobState.Succeeded, ExitCode = 0,
            LogPath = Path.Combine(_root, "j1.log"), Timeout = TimeSpan.FromMinutes(1), StartedAt = now.AddMinutes(-2), EndedAt = now.AddMinutes(-1),
        };
        _state.PutJob(row);
        await _jobs.TellAsync(row, TestContext.Current.CancellationToken);

        var told = _said.ShouldHaveSingleItem();
        told.ShouldContain("pilot job j1 log");
        told.ShouldContain("pilot job j1 log --grep");
        told.ShouldNotContain("is in " + row.LogPath);

        // The command is under the 'pilot job' verb rule a worker's settings carry, so it runs without a prompt.
        ClaudePermissions.Rules(Path.Combine(_root, "pilot-node.exe")).ShouldContain(ClaudePermissions.Rule("Bash", "pilot job"));
    }
}
