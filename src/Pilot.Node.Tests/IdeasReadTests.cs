using Pilot.Contracts;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #518: the node streams its ideas before its first read of the repos (what it restored, or none), so a client could not tell "not read
/// yet" from "none". Its row says whether the ideas have been read since it started, and a change of that is a change of the row.
/// </summary>
public sealed class IdeasReadTests
{
    [Fact]
    public void TheNodeSaysItsIdeasAreReadOnlyAfterItsFirstReadSinceItStarted()
    {
        var state = new NodeState(new InMemoryJournal(), new ManualTime(DateTimeOffset.UnixEpoch));

        state.IdeasRead.ShouldBeFalse();
        state.PutIdeas("pilot", []);
        state.IdeasRead.ShouldBeTrue();

        var other = new NodeState(new InMemoryJournal(), new ManualTime(DateTimeOffset.UnixEpoch));
        other.PutIdeas(["pilot", "tianwen"], []);
        other.IdeasRead.ShouldBeTrue();
    }

    [Fact]
    public void TheRowChangesWhenItsIdeasAreRead()
    {
        NodeRow.Differs(new NodeRow { IdeasRead = false }, new NodeRow { IdeasRead = true }).ShouldBeTrue();
        NodeRow.Differs(new NodeRow { IdeasRead = true }, new NodeRow { IdeasRead = true }).ShouldBeFalse();
    }
}
