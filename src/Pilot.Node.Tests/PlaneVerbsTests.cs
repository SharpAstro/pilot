using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// <c>pilot test</c> and <c>pilot build</c> (pilot #265): the CLI run from a flight's plane against the in-memory node (a <see cref="FakeJobLauncher"/>,
/// no real process) composes CI's own dotnet line from its workflow and queues it as a run job of the caller.
/// </summary>
public sealed class PlaneVerbsTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string SessionId = "c3d4e5f6-0000-4000-8000-000000000000";

    // The shape of this repo's own workflow: a build of the solution and two test projects, all in src.
    private const string Workflow = """
        name: v2 (.NET)
        env:
          BUILD_CONF: Release
        jobs:
          build:
            defaults:
              run:
                working-directory: src
            steps:
            - run: dotnet build Pilot.slnx -c $BUILD_CONF --no-restore
            - run: dotnet test Pilot.Node.Tests -c $BUILD_CONF --no-build --filter 'Category!=Slow'
            - run: dotnet test Pilot.Gui.Tests -c $BUILD_CONF --no-build
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2c-" + Guid.NewGuid().ToString("N")[..8]);
    private NodeHarness? _node;

    private NodeHarness Node => _node ?? throw new InvalidOperationException("the node is started by InitializeAsync");

    private string Plane => Path.Combine(_root, "plane");

    private string Src => Path.Combine(Plane, "src");

    public async ValueTask InitializeAsync()
    {
        _node = await NodeHarness.StartAsync(Ct);
        var runner = Node.App.Services.GetRequiredService<JobRunner>();
        runner.Launcher = new FakeJobLauncher(TimeProvider.System);
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Write(".github/workflows/dotnet.yml", Workflow);
        Write("src/Pilot.Node.Tests/FooTests.cs", "namespace N; public class FooTests { [Xunit.Fact] public void A() { } }\n");
        Write("src/Pilot.Node.Tests/BarTests.cs", "namespace N; public class BarTests { [Xunit.Fact] public void B() { } }\n");
        Write("src/Pilot.Gui.Tests/GuiPageTests.cs", "namespace G; public class GuiPageTests { [Xunit.Fact] public void C() { } }\n");
        Write("src/Pilot.Node/Lib/Readme.txt", "x");
        Node.State.PutFlight(new FlightRow
        {
            Code = "PIL1", Repo = "pilot", RepoPath = Path.Combine(_root, "pilot"), Issue = 1, Branch = "flight/pil1", Worktree = Plane, Base = "main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow,
        });
        Node.State.PutSession(new SessionRow
        {
            Id = "c3d4e5f6", SessionId = SessionId, Name = "worker", Kind = SessionKind.Background, Cwd = Plane,
            Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_node is { } node)
        {
            await node.DisposeAsync();
        }
        TestDirs.DeleteTree(_root);
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(Plane, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? Plane);
        File.WriteAllText(path, text);
    }

    private async Task<(int Exit, string Output)> Pilot(string cwd, params string[] args)
    {
        var output = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", Node.SocketPath, .. args], cwd, output, output, Ct, sessionId: SessionId);
        return (exit, output.ToString());
    }

    private JobRow[] Jobs() => [.. Node.State.Jobs().OrderBy(j => j.Id.Length).ThenBy(j => j.Id, StringComparer.Ordinal)];

    [Fact]
    public async Task ATestNameQueuesOneJobPerCiProjectHoldingAMatchRunInCiFolderAndOwnedAsRunIs()
    {
        var (exit, output) = await Pilot(Path.Combine(Src, "Pilot.Node", "Lib"), "test", "FooTests", "BarTests");

        exit.ShouldBe(0, output);
        var job = Jobs().ShouldHaveSingleItem();
        job.Command.ShouldStartWith("dotnet test Pilot.Node.Tests -c Release");
        job.Command.ShouldContain("FullyQualifiedName~FooTests|FullyQualifiedName~BarTests");
        Path.GetFullPath(job.Cwd).ShouldBe(Path.GetFullPath(Src));
        (job.Owner, job.OwnerName).ShouldBe(("c3d4e5f6", "worker"));
        output.ShouldContain("End your turn now: the node tells you how it ended");
    }

    /// <summary>The line the node composes from CI's own commands is not one a session handed over, so the script review (#224) skips it.</summary>
    [Fact]
    public async Task TheComposedTestLineIsNotSentToTheScriptReview()
    {
        Node.Reviewer.Decide = r => FakeScriptReviewer.Refuse(r, 1, "everything is refused here");

        var (exit, output) = await Pilot(Plane, "test", "FooTests");

        exit.ShouldBe(0, output);
        Node.Reviewer.Calls.ShouldBeEmpty();
        Jobs().ShouldHaveSingleItem().Review.ShouldBeNull();
    }

    [Fact]
    public async Task NamesInSeveralProjectsQueueAJobEachWithOnlyTheTermsThatProjectHolds()
    {
        var (exit, output) = await Pilot(Plane, "test", "FooTests", "GuiPageTests");

        exit.ShouldBe(0, output);
        var jobs = Jobs();
        jobs.Length.ShouldBe(2);
        jobs[0].Command.ShouldContain("Pilot.Node.Tests");
        jobs[0].Command.ShouldContain("FullyQualifiedName~FooTests");
        jobs[0].Command.ShouldNotContain("GuiPageTests");
        jobs[1].Command.ShouldContain("Pilot.Gui.Tests");
        jobs[1].Command.ShouldContain("FullyQualifiedName~GuiPageTests");
        jobs[1].Command.ShouldNotContain("FooTests");
        output.Split('\n').Count(l => l.StartsWith("job ", StringComparison.Ordinal)).ShouldBe(2);
    }

    [Fact]
    public async Task AWordHoldingAnOperatorIsAnExpressionTakenAsWritten()
    {
        var (exit, output) = await Pilot(Plane, "test", "FullyQualifiedName=N.FooTests.A");

        exit.ShouldBe(0, output);
        Jobs().ShouldHaveSingleItem().Command.ShouldContain("FullyQualifiedName=N.FooTests.A");
    }

    [Fact]
    public async Task FailFastAndAWholeSuiteWithItsWhyPassThroughAsForPilotRun()
    {
        var (exit, output) = await Pilot(Plane, "test", "--whole-suite", "the whole of CI's tests, proving the refactor", "--fail-fast");

        exit.ShouldBe(0, output);
        var jobs = Jobs();
        jobs.Select(j => j.Command.Contains("Pilot.Node.Tests") ? "node" : "gui").ShouldBe(["node", "gui"], ignoreOrder: true);
        jobs.ShouldAllBe(j => j.Command.Contains("dotnet test") && j.Command.Contains("-c Release"));
        jobs.ShouldAllBe(j => j.Command.Contains("Category!=Slow"));
    }

    [Fact]
    public async Task ANameMatchingNoTestIsRefusedNamingTheProjectsLookedIn()
    {
        var (exit, output) = await Pilot(Plane, "test", "NoSuchTests");

        exit.ShouldBe(1);
        output.ShouldContain("no test matches NoSuchTests");
        output.ShouldContain("Pilot.Node.Tests");
        output.ShouldContain("Pilot.Gui.Tests");
        output.ShouldContain("pilot run -- <command>");
        Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task NoNameIsRefusedWithoutAWholeSuiteWhy()
    {
        var (exit, output) = await Pilot(Plane, "test");

        exit.ShouldBe(1);
        output.ShouldContain("--whole-suite");
        Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFolderInNoPlaneIsRefusedWithTheWayOutsideOne()
    {
        var outside = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(outside);

        var (exit, output) = await Pilot(outside, "test", "FooTests");
        var (buildExit, buildOutput) = await Pilot(outside, "build");

        (exit, buildExit).ShouldBe((1, 1));
        output.ShouldContain("is in no flight's plane");
        output.ShouldContain("pilot run -- <command>");
        buildOutput.ShouldContain("pilot run -- <command>");
        Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task ARepoWhoseCiNamesNoDotnetTestOrBuildIsRefusedWithTheWay()
    {
        Write(".github/workflows/dotnet.yml", "name: x\njobs:\n  lint:\n    steps:\n    - run: echo hello\n");

        var (exit, output) = await Pilot(Plane, "test", "FooTests");
        var (buildExit, buildOutput) = await Pilot(Plane, "build");

        (exit, buildExit).ShouldBe((1, 1));
        output.ShouldContain("names no dotnet test");
        buildOutput.ShouldContain("names no dotnet build");
        output.ShouldContain("pilot run -- <command>");
        Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task BuildQueuesCiBuildTargetAtCiConfigurationInCiFolder()
    {
        var (exit, output) = await Pilot(Plane, "build");

        exit.ShouldBe(0, output);
        var job = Jobs().ShouldHaveSingleItem();
        job.Command.ShouldBe("dotnet build Pilot.slnx -c Release");
        Path.GetFullPath(job.Cwd).ShouldBe(Path.GetFullPath(Src));
        (job.Owner, job.OwnerName).ShouldBe(("c3d4e5f6", "worker"));
    }

    [Fact]
    public async Task BuildOfAProjectBuildsThatOneAndRefusesAPathOutsideThePlane()
    {
        var (exit, output) = await Pilot(Plane, "build", "Pilot.Node/Pilot.Node.csproj");
        exit.ShouldBe(0, output);
        Jobs().ShouldHaveSingleItem().Command.ShouldBe("dotnet build Pilot.Node/Pilot.Node.csproj -c Release");

        var (outsideExit, outside) = await Pilot(Plane, "build", "../../elsewhere/X.csproj");
        outsideExit.ShouldBe(1);
        outside.ShouldContain("outside the plane");
        Jobs().Length.ShouldBe(1);
    }

    private const string PlatformWorkflow = """
        name: ci
        jobs:
          test:
            steps:
            - run: dotnet test --project src/X.Tests -c Release
        """;

    [Fact]
    public async Task AMicrosoftTestingPlatformRepoGetsProjectAndFilterClassAsCiNamesIt()
    {
        Write(".github/workflows/dotnet.yml", PlatformWorkflow);
        Write("global.json", """{ "test": { "runner": "Microsoft.Testing.Platform" } }""");
        Write("src/X.Tests/ThingTests.cs", "namespace N; public class ThingTests { [Xunit.Fact] public void A() { } }\n");

        var (exit, output) = await Pilot(Plane, "test", "ThingTests");

        exit.ShouldBe(0, output);
        var job = Jobs().ShouldHaveSingleItem();
        // Quoted for the node's shell: sh would glob the star, pwsh does not.
        var filter = ShellLine.Quote("*.ThingTests", OperatingSystem.IsWindows());
        job.Command.ShouldBe($"dotnet test --project src/X.Tests -c Release --filter-class {filter}");
        job.Command.ShouldNotContain("--filter ");
        Path.GetFullPath(job.Cwd).ShouldBe(Path.GetFullPath(Plane));
    }

    [Fact]
    public async Task AVsTestExpressionInAPlatformRepoIsRefusedNamingTheWayThatWorks()
    {
        Write(".github/workflows/dotnet.yml", PlatformWorkflow);
        Write("global.json", """{ "test": { "runner": "Microsoft.Testing.Platform" } }""");
        Write("src/X.Tests/ThingTests.cs", "namespace N; public class ThingTests { [Xunit.Fact] public void A() { } }\n");

        var (exit, output) = await Pilot(Plane, "test", "FullyQualifiedName=N.ThingTests.A");

        exit.ShouldBe(1);
        output.ShouldContain("Microsoft.Testing.Platform");
        output.ShouldContain("pilot run -- dotnet test --project");
        Jobs().ShouldBeEmpty();
    }
}
