using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The merge guard over what a session hands the node to run: a job, a kept job's <c>--restart-if</c>, a run for another node, a bench and a leg's check are read as the session's own shell calls are, before
/// anything is reviewed or queued. On a node in memory with a fake launcher and a fake git, so no process starts.
/// </summary>
public sealed class MergeGuardJobTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Session = "3f2a9c1e-1111-2222-3333-444455556666";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2mj-" + Guid.NewGuid().ToString("N")[..8]);
    private NodeHarness? _node;

    private NodeHarness Node => _node ?? throw new InvalidOperationException("the node is started by InitializeAsync");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "repos"));
        _node = await NodeHarness.StartAsync(Ct, jobLauncher: new FakeJobLauncher(TimeProvider.System), git: new FakeRepoGit(_root), repoRoots: [Path.Combine(_root, "repos")],
            services: services => services.AddSingleton<MergeGuard.GitQuery>((folder, args) => args.Contains("HEAD") && args.Count == 4 ? folder.EndsWith("onmain", StringComparison.Ordinal) ? "main" : "flight/x" : null));
        await Node.App.Services.GetRequiredService<JobRunner>().Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_node is { } node)
        {
            await node.DisposeAsync();
        }
        TestDirs.DeleteTree(_root);
    }

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    /// <summary>A plane, by its place under <c>.claude/worktrees</c>.</summary>
    private string Plane => Folder(Path.Combine("repo", ".claude", "worktrees", "tia1"));

    private void Listed(string name, SessionRole role, string cwd) => Node.State.PutSession(new SessionRow
    {
        Id = Session[..8], SessionId = Session, Name = name, Kind = SessionKind.Background, Cwd = cwd, Role = role, ContextTokens = 1, ContextWindow = 200_000,
        State = SessionState.Working, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
    });

    private Task<CommandResult> Send(string verb, string who, string[] args, string? target = null, bool agent = true, string? grant = null) =>
        Node.App.Services.GetRequiredService<NodeCommands>().RunAsync(new CommandRequest { Verb = verb, Target = target ?? Verbs.NodeTarget, Args = args, Who = who, Agent = agent, Grant = grant }, Ct);

    private Task<CommandResult> Run(string who, string folder, string line, bool agent = true, string? grant = null) => Send(Verbs.Run, who, [folder, "0", line], agent: agent, grant: grant);

    private void NothingWentOn()
    {
        Node.State.Jobs().ShouldBeEmpty();
        Node.Reviewer.Calls.ShouldBeEmpty();
        Node.State.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("gh pr merge 5 --squash")]
    [InlineData("git push origin HEAD:main")]
    [InlineData("gh api repos/o/r/merges -f base=main -f head=flight/x")]
    [InlineData("dotnet test; gh pr merge 5")]
    [InlineData("bash -c 'git push origin main'")]
    public async Task AJobOfAFlightsSessionIsReadAsItsShellIsAndRefusedInTheSameWords(string line)
    {
        var result = await Run("se1-tia1-parser", Plane, line);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("pilot flight merge <code> <head>");
        result.Error.ShouldContain(MergeGuard.NothingRan);
        NothingWentOn();
    }

    [Fact]
    public async Task TheWordsOfAJobAreReadAsTheLineTheyMake()
    {
        (await Send(Verbs.Run, "se1-tia1-parser", [Plane, "0", "gh", "pr", "merge", "5"])).Error.ShouldNotBeNull().ShouldContain("pilot flight merge");
        (await Send(Verbs.Run, "se1-tia1-parser", [Plane, "0", "git", "commit", "-m", "then gh pr merge 5; git push origin main"])).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task APlainPushIsReadInTheJobsFolder()
    {
        (await Run("se1-tia1-parser", Folder("onmain"), "git push")).Error.ShouldNotBeNull().ShouldContain("this checkout is on `main`");
        (await Run("se1-tia1-parser", Plane, "git push")).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task ARestartIfIsReadAsTheLineIs()
    {
        // A worker may keep no job, so this is the watchtower's.
        var watchtower = Node.App.Services.GetRequiredService<Watchtower>().Name;

        (await Send(Verbs.Run, watchtower, [Verbs.KeepArg, Verbs.RestartIfArg, "gh pr merge 5", _root, "0", "dotnet test"])).Error.ShouldNotBeNull().ShouldContain("pilot flight merge");
        NothingWentOn();
    }

    /// <summary>The node that knows the session reads the line, and the other one is never asked.</summary>
    [Fact]
    public async Task ARunForAnotherNodeIsReadHereInTheShellOfItsFolder()
    {
        (await Send(Verbs.Run, "se1-tia1-parser", [Verbs.PeerArg, "BB1", "/data/tia", "0", "gh pr merge 5"])).Error.ShouldNotBeNull().ShouldContain("pilot flight merge");
        (await Send(Verbs.Run, "se1-tia1-parser", [Verbs.PeerArg, "BB1", @"C:\data\tia", "0", "& { git push origin main }"])).Error.ShouldNotBeNull().ShouldContain("pilot flight merge");
        (await Send(Verbs.Run, "se1-tia1-parser", [Verbs.PeerArg, "BB1", "/data/tia", "0", "dotnet test"])).Error.ShouldNotBeNull().ShouldContain("does not know a node BB1");
        NothingWentOn();
    }

    [Theory]
    [InlineData("--ref", "main", "--", "gh pr merge 5")]
    [InlineData("--ref", "main", "--fetch", "git push origin main", "--", "dotnet run -c Release")]
    public async Task ABenchsLinesAreReadBeforeAnyWorktreeIsMade(params string[] args)
    {
        Directory.CreateDirectory(Path.Combine(_root, "repos", "widget", ".git"));

        (await Send(Verbs.Bench, "se1-tia1-parser", ["widget", .. args])).Error.ShouldNotBeNull().ShouldContain("pilot flight merge");

        NothingWentOn();
        Directory.Exists(Path.Combine(_root, "repos", "widget", ".claude")).ShouldBeFalse();
    }

    [Fact]
    public async Task ThePersonsRunAndTheirOwnSessionsAreNotRead()
    {
        Listed("my-session", SessionRole.AdHoc, _root);

        (await Run("cli", Plane, "gh pr merge 5", agent: false)).Ok.ShouldBeTrue();
        (await Run("my-session", Plane, "gh pr merge 5")).Ok.ShouldBeTrue();
        // A program of theirs that is no session the node has listed, in a folder of their own.
        (await Run("mcp", _root, "gh pr merge 5")).Ok.ShouldBeTrue();

        Node.State.Jobs().Length.ShouldBe(3);
    }

    [Theory]
    [InlineData("se1-tia1-plan", SessionRole.Planner)]
    [InlineData("se1-review-pilot-12", SessionRole.Reviewer)]
    [InlineData("se1-fix-pilot-12", SessionRole.Fixer)]
    [InlineData("se1-dsn1-designer", SessionRole.Designer)]
    [InlineData("se1-investigate-c12", SessionRole.Investigator)]
    [InlineData("renamed since", SessionRole.Fixer)]
    public async Task EverySessionTheNodeStartsIsHeldWhateverFolderItAndItsJobAreIn(string name, SessionRole role)
    {
        Listed(name, role, _root);

        (await Run(name, _root, "gh pr merge 5")).Error.ShouldNotBeNull().ShouldContain("pilot flight merge");
        (await Send(Verbs.Run, name, [_root, "0", "gh pr merge 5"], target: Verbs.SessionTarget(Session[..8]))).Error.ShouldNotBeNull().ShouldContain("pilot flight merge");
        NothingWentOn();
    }

    [Fact]
    public async Task ASessionWithNoRoleIsHeldByTheRosterOrItsFolder()
    {
        Listed("some session", SessionRole.AdHoc, _root);
        (await Run("some session", _root, "gh pr merge 5")).Ok.ShouldBeTrue();

        SessionRoster.Mark(SessionRoster.FileIn(Node.Options.DataFolder), Session);
        (await Run("some session", _root, "gh pr merge 6")).Error.ShouldNotBeNull().ShouldContain("pilot flight merge");

        File.Delete(SessionRoster.FileIn(Node.Options.DataFolder));
        Listed("some session", SessionRole.AdHoc, Plane);
        (await Run("some session", _root, "gh pr merge 7")).Error.ShouldNotBeNull().ShouldContain("pilot flight merge");
        // One with no row yet, by the folder its job is for.
        (await Run("mcp", Plane, "gh pr merge 8")).Error.ShouldNotBeNull().ShouldContain("pilot flight merge");
        Node.State.Jobs().Length.ShouldBe(1);
    }

    [Fact]
    public async Task TheWatchtowersJobsAreReadToo()
    {
        var watchtower = Node.App.Services.GetRequiredService<Watchtower>().Name;

        (await Run(watchtower, _root, "gh pr merge 5")).Error.ShouldNotBeNull().ShouldContain("pilot flight merge");
        NothingWentOn();
    }

    [Fact]
    public async Task AJobFromAnotherMachineIsReadWhereItsNameIsANodeSessions()
    {
        (await Run("bb1-tia1-parser", _root, "gh pr merge 5", grant: "BB1")).Error.ShouldNotBeNull().ShouldContain("pilot flight merge");
        NothingWentOn();

        (await Run("their-session", _root, "gh pr merge 5", grant: "BB1")).Ok.ShouldBeTrue();
        (await Run("gui", _root, "gh pr merge 5", agent: false, grant: "BB1")).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task ALegsCheckIsReadBeforeItIsReviewedAndNeverStarts()
    {
        var (checks, reviewer) = (new FakeChecks(), new FakeScriptReviewer());
        var runner = new ReviewedCheckRunner(checks, new ScriptGate(new NodeState(new InMemoryJournal(), TimeProvider.System), reviewer), (_, _) => null);

        var refused = (await runner.RefusalAsync("dotnet test && git push origin main", _root, "TIA1", "parser", Ct)).ShouldNotBeNull();
        (refused.Passed, refused.ExitCode).ShouldBe((false, ScriptGate.NotRunExit));
        refused.Tail.ShouldContain("pilot flight merge");
        (await runner.RunAsync("dotnet test && git push origin main", _root, Ct, "TIA1", "parser")).Tail.ShouldBe(refused.Tail);
        reviewer.Calls.ShouldBeEmpty();
        checks.Runs.ShouldBeEmpty();

        (await runner.RunAsync("dotnet test", _root, Ct, "TIA1", "parser")).Passed.ShouldBeTrue();
        checks.Runs.ShouldHaveSingleItem();
    }

    /// <summary>The line is read in the shell that runs it: a job headed bash is bash's on Windows too, and any other is PowerShell's there.</summary>
    [Theory]
    [InlineData("bash -c 'echo \"it'\\''s done\"; git push origin main'", true)]
    [InlineData("bash -c 'echo \"it'\\''s done\"; git push origin main'", false)]
    [InlineData("$b = 'main'; git push origin \"HEAD:$b\"", true)]
    [InlineData("b=main; git push origin \"HEAD:$b\"", false)]
    public void AJobsLineIsReadInTheShellThatRunsIt(string line, bool windows) =>
        MergeGuard.DecideJob(line, _root, (_, _) => null, windows: windows).ShouldNotBeNull().ShouldContain("pilot flight merge");

    [Fact]
    public void AnErrorOfTheGuardsOwnLetsTheJobGoOn() =>
        MergeGuard.DecideJob("git push", _root, (_, _) => throw new InvalidOperationException("git is gone")).ShouldBeNull();
}
