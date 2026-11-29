using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A failed heavy job's tell lists each distinct compiler error once and says to fix all of them before the next full run (#1396).</summary>
public sealed class CompileErrorTellTests : IDisposable
{
    private const string Heavy = "dotnet test Pilot.Node.Tests -c Release";
    private const string Rule = "fix all of them and compile the project before the next full run";

    private readonly string _root = Directory.CreateTempSubdirectory("compile-tell-").FullName;
    private readonly NodeState _state = new NodeState(new InMemoryJournal(), TimeProvider.System);
    private readonly JobRunner _jobs;
    private readonly List<string> _said = [];

    public CompileErrorTellTests()
    {
        _jobs = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), TimeProvider.System)
        {
            Log = TextWriter.Synchronized(new StringWriter()),
            Say = (command, _) =>
            {
                _said.Add(command.Args is { Length: > 0 } a ? string.Join(' ', a) : command.ToString() ?? "");
                return Task.FromResult(_state.Complete(command, null, way: SayWays.Relayed));
            },
        };
        _state.PutSession(new SessionRow
        {
            Id = "w0000001", SessionId = "w0000001-0000-4000-8000-000000000000", Name = "de1-ce-w1", Kind = SessionKind.Background, Cwd = _root,
            Role = SessionRole.Worker, Flight = "CE1", Leg = "one", ContextTokens = 0, ContextWindow = 200_000, SpendWeighted = 0, State = SessionState.Idle,
            LastResponseAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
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

    private async Task<string> TellAsync(string command, JobState state, string[] logLines)
    {
        var log = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".log");
        await File.WriteAllLinesAsync(log, logLines, TestContext.Current.CancellationToken);
        var row = new JobRow
        {
            Id = "j" + _said.Count, Command = command, Cwd = _root, Owner = "w0000001", State = state, ExitCode = state == JobState.Succeeded ? 0 : 1,
            Error = state == JobState.Succeeded ? null : "exit code 1", LogPath = log, Timeout = TimeSpan.FromMinutes(1),
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2), EndedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        };
        _state.PutJob(row);
        var before = _said.Count;
        await _jobs.TellAsync(row, TestContext.Current.CancellationToken, logLines.TakeLast(3).ToArray());
        _said.Count.ShouldBe(before + 1);
        return _said[^1];
    }

    private static string Error(int n, string project = "A.csproj") =>
        $@"C:\w\src\F{n}.cs({n},5): error CS{1000 + n}: Problem {n} [C:\w\src\{project}]";

    [Fact]
    public async Task RepeatedErrorsAreListedOnceEachWithTheRule()
    {
        // MSBuild prints each error in its stream, again per project, and again in its summary without the project.
        var log = new List<string> { Error(1), Error(2), Error(1, "B.csproj"), Error(2, "B.csproj"), "Build FAILED." };
        log.AddRange([$@"C:\w\src\F1.cs(1,5): error CS1001: Problem 1", $@"C:\w\src\F2.cs(2,5): error CS1002: Problem 2"]);

        var text = await TellAsync(Heavy, JobState.Failed, [.. log]);

        text.ShouldContain("2 distinct");
        text.ShouldContain(@"C:\w\src\F1.cs(1,5): error CS1001: Problem 1");
        text.ShouldContain(@"C:\w\src\F2.cs(2,5): error CS1002: Problem 2");
        // The last lines of the log are quoted after the block, so each error is counted in the block alone.
        var block = text[..text.IndexOf("Its last lines", StringComparison.Ordinal)];
        block.Split("error CS1001").Length.ShouldBe(2);
        block.Split("error CS1002").Length.ShouldBe(2);
        text.ShouldContain(Rule);
        text.IndexOf("error CS1001", StringComparison.Ordinal).ShouldBeLessThan(text.IndexOf("Its last lines", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheListIsCappedAndSaysHowManyMore()
    {
        var log = Enumerable.Range(1, 45).Select(n => Error(n)).ToArray();

        var text = await TellAsync(Heavy, JobState.Failed, log);

        text.ShouldContain("45 distinct");
        text.ShouldContain("error CS1030:");
        text.ShouldNotContain("error CS1031:");
        text.ShouldContain("and 15 more");
        text.ShouldContain(Rule);
    }

    [Fact]
    public async Task AFailedTestWithNoCompilerErrorCarriesNoSuchBlock()
    {
        var text = await TellAsync(Heavy, JobState.Failed, ["  Failed Ns.Class.Method [11 s]", "Failed!  - Failed: 1, Passed: 5"]);

        text.ShouldNotContain(Rule);
        text.ShouldNotContain("compiler errors");
    }

    [Fact]
    public async Task ASucceededJobCarriesNoSuchBlock()
    {
        var text = await TellAsync(Heavy, JobState.Succeeded, [Error(1)]);

        text.ShouldNotContain(Rule);
    }

    [Fact]
    public async Task ALightJobCarriesNoSuchBlock()
    {
        var text = await TellAsync("echo hi", JobState.Failed, [Error(1)]);

        text.ShouldNotContain(Rule);
    }
}
