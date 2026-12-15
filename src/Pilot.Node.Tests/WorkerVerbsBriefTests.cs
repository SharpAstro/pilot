using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The worker brief names pilot test, pilot build and pilot git first, before its job and git rules (#265).</summary>
public sealed class WorkerVerbsBriefTests
{
    private static readonly FlightRow Flight = new()
    {
        Code = "PIL1", Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Branch = "flight/pil1", Worktree = "/r/pilot/.claude/worktrees/pil1",
        Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private static readonly LegRow Leg = new() { Flight = "PIL1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned };

    private static string Brief(string? cli = "pilot", string? socket = null) => Briefs.For(Flight, Leg, [Leg], cli: cli, socket: socket);

    [Fact]
    public void TheBriefNamesEachVerbWithTheCliItIsGiven()
    {
        var brief = Brief();

        brief.ShouldContain("`pilot test <TestClass>...`");
        brief.ShouldContain("`pilot build [<project>]`");
        brief.ShouldContain("`pilot git status|diff|log|commit \"<message>\"|fetch|merge|sync`");
        brief.ShouldContain("pilot run --node <name> --cwd <full path on that node> -- <command>`");
        brief.ShouldContain("never falls back to this machine");
        brief.ShouldContain("Push and rebase are not verbs");
        brief.ShouldContain("the base comes in by a merge");
        brief.ShouldContain("Raw shell is for reading files");
    }

    [Fact]
    public void TheVerbsCarryTheNodesSocketWhenItIsNotTheDefaultOne()
    {
        var brief = Brief(@"C:\Program Files\pilot\pilot.exe", @"D:\s\pilot.sock");

        brief.ShouldContain(@"`""C:\Program Files\pilot\pilot.exe"" --node-socket ""D:\s\pilot.sock"" test <TestClass>...`");
        brief.ShouldContain(@"`""C:\Program Files\pilot\pilot.exe"" --node-socket ""D:\s\pilot.sock"" build [<project>]`");
        brief.ShouldContain(@"--node-socket ""D:\s\pilot.sock"" git status|diff|log|commit");
    }

    [Fact]
    public void TheSectionComesBeforeTheJobAndGitRules()
    {
        var brief = Brief();
        var section = brief.IndexOf("## Build, test and git: the node's verbs first", StringComparison.Ordinal);

        section.ShouldBeGreaterThan(0);
        section.ShouldBeLessThan(brief.IndexOf("## Keeping the node told", StringComparison.Ordinal));
        section.ShouldBeLessThan(brief.IndexOf("A branch takes its base by a merge", StringComparison.Ordinal));
    }

    [Fact]
    public void TheStartStepBringsTheBaseInWithPilotGitMerge()
    {
        var brief = Brief();

        brief.ShouldContain("bring the base in: `pilot git merge`");
        brief.ShouldContain("commit the merge with `pilot git commit \"<message>\"`");
        brief.ShouldNotContain("`git merge --no-edit");
    }

    [Fact]
    public void TheBriefKeepsItsNoEmDashRule()
    {
        Brief().ShouldNotContain("—");
    }
}
