using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The CLI's lines for a job handed to another node (pilot #229): <c>pilot jobs</c> says where it runs and its id there, and the way to read it
/// there is the command that names that node, never a log path this node does not have. Pure formatting, on fakes.
/// </summary>
public sealed class RemoteJobLineTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    private static JobRow Mirror() => new()
    {
        Id = "j7", Command = "dotnet test src/Pilot.Node.Tests", Cwd = "C:/work/pilot", Owner = "c3d4e5f6", OwnerName = "se1-pil229-remote-show",
        State = JobState.Running, LogPath = "", Timeout = TimeSpan.FromHours(1), StartedAt = DateTimeOffset.UtcNow, Node = "DE1", RemoteId = "j59",
    };

    [Fact]
    public void AMirrorRowsLineSaysTheNodeItRunsOnAndItsIdThere()
    {
        PilotCommand.JobLine(Mirror()).ShouldStartWith("j7  on DE1 as j59  running  dotnet test src/Pilot.Node.Tests  (se1-pil229-remote-show");
    }

    [Fact]
    public void AJobOfThisNodeSaysNothingOfAnotherNode()
    {
        var line = PilotCommand.JobLine(Mirror() with { Node = null, RemoteId = null });
        line.ShouldStartWith("j7  running  ");
        line.ShouldNotContain(" on ");
    }

    [Fact]
    public void ThePlaceIsOneWordingEverywhere()
    {
        Mirror().RunsOn.ShouldBe("on DE1 as j59");
        (Mirror() with { RemoteId = null }).RunsOn.ShouldBe("on DE1");
        (Mirror() with { Node = null }).RunsOn.ShouldBeNull();
    }

    [Fact]
    public void ReadingAMirrorRowNamesTheNodeAndTheIdThereNotALogPathHere()
    {
        var said = JobLog.ReadWith(Mirror(), "its whole output");
        said.ShouldContain("`pilot job j59 log --node DE1` prints its whole output");
        said.ShouldContain("`pilot job j59 log --node DE1 --grep <pattern>`");
        said.ShouldNotContain("pilot job j7 ");
        JobLog.ReadWith(Mirror() with { Node = null, RemoteId = null }, "its whole output").ShouldContain("`pilot job j7 log` prints its whole output");
    }
}
