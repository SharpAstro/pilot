using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The search rule over what a session hands the node to run (#2256): a job, its <c>--restart-if</c>, a bench's lines and a leg's check are read by the node that would run them, whoever's session it is, before anything
/// is reviewed or queued. On a node in memory with a fake launcher, a fake git and places that no machine has, so no process starts.
/// </summary>
public sealed class SearchJobTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Wide = "find \"$HOME\" -name '*.cr3'";

    private static SearchPlaces Places => OperatingSystem.IsWindows() ? FakePlaces.Windows : FakePlaces.Linux;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2sj-" + Guid.NewGuid().ToString("N")[..8]);
    private NodeHarness? _node;

    private NodeHarness Node => _node ?? throw new InvalidOperationException("the node is started by InitializeAsync");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Path.Combine(_root, "repos", "widget", ".git"));
        _node = await NodeHarness.StartAsync(Ct, jobLauncher: new FakeJobLauncher(TimeProvider.System), git: new FakeRepoGit(_root), repoRoots: [Path.Combine(_root, "repos")],
            services: services =>
            {
                services.AddSingleton<MergeGuard.GitQuery>((_, _) => null);
                services.AddSingleton(Places);
            });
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

    private string WatchtowerName => Node.App.Services.GetRequiredService<Watchtower>().Name;

    private Task<CommandResult> Send(string verb, string who, string[] args, bool agent = true, string? grant = null, string? personsWord = null) =>
        Node.App.Services.GetRequiredService<NodeCommands>().RunAsync(new CommandRequest { Verb = verb, Target = Verbs.NodeTarget, Args = args, Who = who, Agent = agent, Grant = grant, PersonsWord = personsWord }, Ct);

    private Task<CommandResult> Run(string who, string line, bool agent = true, string? grant = null, string? personsWord = null) => Send(Verbs.Run, who, [_root, "0", line], agent, grant, personsWord);

    private void Refused(CommandResult result)
    {
        result.Ok.ShouldBeFalse();
        var error = result.Error.ShouldNotBeNull();
        error.ShouldContain("a search that wide");
        error.ShouldContain("your home folder");
        error.ShouldContain(MergeGuard.NothingRan);
        NothingWentOn();
    }

    private void NothingWentOn()
    {
        Node.State.Jobs().ShouldBeEmpty();
        Node.Reviewer.Calls.ShouldBeEmpty();
        Node.State.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task ThePersonsOwnSessionOfAnotherMachineIsRefused() => Refused(await Run("their-session", Wide, grant: "BB1"));

    [Theory]
    // The person's own session on this machine, a program of theirs the node has not listed, and a flight's session.
    [InlineData("my-session")]
    [InlineData("mcp")]
    [InlineData("se1-tia1-parser")]
    public async Task ASessionOnThisMachineIsRefused(string who) => Refused(await Run(who, Wide));

    [Fact]
    public async Task TheWatchtowerIsRefusedAtThePersonsWordToo()
    {
        Refused(await Run(WatchtowerName, Wide));
        Refused(await Run(WatchtowerName, Wide, personsWord: "find my pictures"));
    }

    [Theory]
    [InlineData("find ~ -name '*.cr3'")]
    [InlineData("bash -c 'find \"$HOME\" -name \"*.cr3\"'")]
    [InlineData("Get-ChildItem -Recurse -Path $HOME -Filter *.cr3")]
    [InlineData("rg needle ~")]
    public async Task EveryKindOfWideLineIsRefused(string line) => Refused(await Run("my-session", line));

    [Fact]
    public async Task ASearchOfACloserSubfolderGoesOn() => (await Run("my-session", "find ~/source -name '*.cr3'")).Ok.ShouldBeTrue();

    [Fact]
    public async Task ARestartIfIsReadAsTheLineIs() =>
        Refused(await Send(Verbs.Run, WatchtowerName, [Verbs.KeepArg, Verbs.RestartIfArg, Wide, _root, "0", "dotnet test"]));

    [Theory]
    // The fetch step, then the benchmark's own line.
    [InlineData("--ref", "main", "--fetch", Wide, "--", "dotnet run -c Release")]
    [InlineData("--ref", "main", "--", Wide)]
    public async Task ABenchsLinesAreReadBeforeAnyWorktreeIsMade(params string[] args)
    {
        Refused(await Send(Verbs.Bench, "my-session", ["widget", .. args]));
        Directory.Exists(Path.Combine(_root, "repos", "widget", ".claude")).ShouldBeFalse();
    }

    [Fact]
    public async Task ALegsCheckIsReadBeforeItIsReviewedAndNeverStarts()
    {
        var (checks, reviewer) = (new FakeChecks(), new FakeScriptReviewer());
        var runner = new ReviewedCheckRunner(checks, new ScriptGate(new NodeState(new InMemoryJournal(), TimeProvider.System), reviewer), (_, _) => null, Places);

        var refused = (await runner.RefusalAsync(Wide, _root, "TIA1", "parser", Ct)).ShouldNotBeNull();
        (refused.Passed, refused.ExitCode).ShouldBe((false, ScriptGate.NotRunExit));
        refused.Tail.ShouldContain("a search that wide");
        (await runner.RunAsync(Wide, _root, Ct, "TIA1", "parser")).Tail.ShouldBe(refused.Tail);
        reviewer.Calls.ShouldBeEmpty();
        checks.Runs.ShouldBeEmpty();

        (await runner.RunAsync("dotnet test", _root, Ct, "TIA1", "parser")).Passed.ShouldBeTrue();
        checks.Runs.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task WhatThePersonTypesPassesHereAndFromAnotherMachine()
    {
        (await Run("cli", Wide, agent: false)).Ok.ShouldBeTrue();
        (await Run("gui", Wide, agent: false, grant: "BB1")).Ok.ShouldBeTrue();
        Node.State.Jobs().Length.ShouldBe(2);
    }

    /// <summary>Only the node that runs it knows its home and OneDrive folders, so the sender's node leaves the search rule to it, while the merge rule reads it here.</summary>
    [Fact]
    public async Task ARunForAnotherNodeIsNotReadByTheSearchRuleHereAndStillIsByTheMergeRule()
    {
        (await Send(Verbs.Run, "se1-tia1-parser", [Verbs.PeerArg, "BB1", "/data/tia", "0", Wide])).Error.ShouldNotBeNull().ShouldContain("does not know a node BB1");
        (await Send(Verbs.Run, "se1-tia1-parser", [Verbs.PeerArg, "BB1", "/data/tia", "0", "gh pr merge 5"])).Error.ShouldNotBeNull().ShouldContain("pilot flight merge");
        NothingWentOn();
    }

    /// <summary>A line runs in pwsh on Windows unless it is headed bash, and <c>$HOME</c> and <c>find</c> are read for the shell that runs it.</summary>
    [Theory]
    [InlineData(Wide, true)]
    [InlineData(Wide, false)]
    [InlineData("bash -c 'find \"$HOME\" -name x'", true)]
    public void AJobsLineIsReadInTheShellThatRunsIt(string line, bool windows) =>
        MergeGuard.DecideJob(line, @"C:\work", (_, _) => null, windows: windows, merges: false, places: windows ? FakePlaces.Windows : FakePlaces.Linux)
            .ShouldNotBeNull().ShouldContain("a search that wide");

    [Theory]
    [InlineData("root=\"$HOME\"; find \"$root\" -name '*.cr3'", false)]
    [InlineData("$root = $env:USERPROFILE; Get-ChildItem $root -Recurse", true)]
    [InlineData("foreach ($f in Get-ChildItem $HOME -Recurse) { $f.Name }", true)]
    public void APlaceInAVariableOrALoopIsReadInAJobsLine(string line, bool windows) =>
        MergeGuard.DecideJob(line, @"C:\work", (_, _) => null, windows: windows, merges: false, places: windows ? FakePlaces.Windows : FakePlaces.Linux)
            .ShouldNotBeNull().ShouldContain("a search that wide");

    [Fact]
    public void WindowsOwnFindGoesIntoNoFolder() =>
        MergeGuard.DecideJob("dir | find /i \"cr3\"", @"C:\work", (_, _) => null, windows: true, merges: false, places: FakePlaces.Windows).ShouldBeNull();
}
