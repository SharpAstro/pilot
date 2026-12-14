using System.ComponentModel;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What a job's kill counts as "gone already" (#1842): a tree kill whose member exited before it was reached throws an
/// <see cref="AggregateException"/> around that member's <see cref="Win32Exception"/>, and that is no failure of the cancel. On constructed
/// exceptions: no process is started.
/// </summary>
public sealed class JobProcessKillTests
{
    public static TheoryData<string, Exception> GoneAlready => new()
    {
        { "exited before the kill", new InvalidOperationException("No process is associated with this object.") },
        { "handle closed", new Win32Exception(6, "The handle is invalid.") },
        { "a remote process", new NotSupportedException() },
        { "a tree member gone", new AggregateException("Not all processes in process tree could be terminated.", new Win32Exception(6, "The handle is invalid.")) },
        { "two members gone", new AggregateException(new Win32Exception(6), new InvalidOperationException()) },
        { "nested", new AggregateException(new AggregateException(new Win32Exception(5))) },
    };

    public static TheoryData<string, Exception> RealFailures => new()
    {
        { "an unrelated fault", new IOException("disk") },
        { "one member gone, one real fault", new AggregateException(new Win32Exception(6), new IOException("disk")) },
        { "an empty aggregate", new AggregateException() },
    };

    /// <summary>A kill that says only that the process or a member of its tree was gone already is taken as done.</summary>
    [Theory]
    [MemberData(nameof(GoneAlready))]
    public void AKillThatFindsItsProcessOrATreeMemberGoneIsGoneAlready(string why, Exception ex)
    {
        JobProcess.IsGoneAlready(ex).ShouldBeTrue(why);
    }

    /// <summary>Any other fault, alone or beside a gone member, is not hidden.</summary>
    [Theory]
    [MemberData(nameof(RealFailures))]
    public void AnyOtherFaultOfTheKillIsNotTakenAsGone(string why, Exception ex)
    {
        JobProcess.IsGoneAlready(ex).ShouldBeFalse(why);
    }

    /// <summary>ProcessContainment.KillTree (the bounded wait's kill) takes a gone tree member as gone, not as a thrown cancel.</summary>
    [Theory]
    [MemberData(nameof(GoneAlready))]
    public void KillTreeTakesAGoneMemberAsGone(string why, Exception ex)
    {
        ProcessContainment.KillTree(() => throw ex).ShouldBeFalse(why);
    }

    /// <summary>A real fault of the tree kill still surfaces from KillTree.</summary>
    [Theory]
    [MemberData(nameof(RealFailures))]
    public void KillTreeDoesNotHideAnyOtherFault(string why, Exception ex)
    {
        Should.Throw<Exception>(() => ProcessContainment.KillTree(() => throw ex), why);
    }

    /// <summary>A kill that succeeds reports true.</summary>
    [Fact]
    public void KillTreeReportsASuccessfulKill()
    {
        ProcessContainment.KillTree(() => { }).ShouldBeTrue();
    }
}
