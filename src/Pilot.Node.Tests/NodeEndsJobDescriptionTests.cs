using Node.Lib.Processes;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The three texts the node's job-object read maps to, and the none case (SharpAstro/.github#19).</summary>
public sealed class NodeEndsJobDescriptionTests
{
    [Fact]
    public void No_job_is_null() => NodeEnds.Describe(null).ShouldBeNull();

    [Fact]
    public void Unreadable_limits_say_so_and_do_not_kill()
    {
        var d = NodeEnds.Describe(new OwnJobObject(false, false));
        d.ShouldNotBeNull();
        d.Value.Text.ShouldBe("in a job object (its limits could not be read)");
        d.Value.KillOnClose.ShouldBeFalse();
    }

    [Fact]
    public void Kill_on_close_job_uses_the_kill_text()
    {
        var d = NodeEnds.Describe(new OwnJobObject(true, true));
        d.ShouldNotBeNull();
        d.Value.Text.ShouldBe(NodeEnds.KillOnCloseText);
        d.Value.KillOnClose.ShouldBeTrue();
    }

    [Fact]
    public void Plain_job_says_it_does_not_kill()
    {
        var d = NodeEnds.Describe(new OwnJobObject(true, false));
        d.ShouldNotBeNull();
        d.Value.Text.ShouldBe("in a job object that does not kill on close");
        d.Value.KillOnClose.ShouldBeFalse();
    }
}
