using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The worker brief tells a worker to make every edit, compile cheaply, and only then queue the full build-and-test job (pilot #1396).</summary>
public sealed class CompileFirstBriefTests
{
    private static readonly FlightRow Flight = new()
    {
        Code = "PIL1", Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Branch = "flight/pil1", Worktree = "/r/pilot/.claude/worktrees/pil1",
        Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private static string Brief()
    {
        var leg = new LegRow { Flight = "PIL1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned };
        return Briefs.For(Flight, leg, [leg]);
    }

    [Fact]
    public void TheWorkerBriefSaysToCompileCheaplyAfterTheEditsAndBeforeTheFullJob()
    {
        var brief = Brief();

        brief.ShouldContain("Compile first: make every edit the leg asks for, then compile cheaply");
        brief.ShouldContain("build the changed library project directly");
        brief.ShouldContain("only then queue the full build-and-test job; one small fix is never its own full run");
    }

    [Fact]
    public void TheWorkerBriefNamesTheExactLightCommandForATestProject()
    {
        Brief().ShouldContain(" run -- dotnet build <Tests> -c Release -p:BuildProjectReferences=false`");
    }

    [Fact]
    public void TheLightCommandTheBriefNamesIsLightAndTheSameBuildWithoutItIsHeavy()
    {
        DotnetCommand.IsHeavyLine("dotnet build X.Tests/X.Tests.csproj -c Release -p:BuildProjectReferences=false").ShouldBeFalse();
        DotnetCommand.IsHeavyLine("dotnet build X.Tests/X.Tests.csproj -c Release").ShouldBeTrue();
    }

    [Fact]
    public void TheBriefKeepsItsNoEmDashRule()
    {
        Brief().ShouldNotContain("—");
    }
}
