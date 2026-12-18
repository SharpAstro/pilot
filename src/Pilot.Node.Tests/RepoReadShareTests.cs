using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>#1503: which node reads a repo's GitHub issue half, and when a peer's read may stand in for this node's own. Pure: no clock, no process.</summary>
public sealed class RepoReadShareTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Bound = TimeSpan.FromMinutes(18);

    private const string Repo = "SharpAstro/alpha";

    private static PrReadPeer Peer(string name, bool stamped = true, bool flying = false) =>
        new(name, new PullRequestsRow { ReadAt = Noon, RepoReads = stamped ? [new PullRequestRepoRead(Repo, Noon, name, flying)] : [] }, flying ? [Repo] : []);

    private static RepoGitHubRead Read(DateTimeOffset? readAt = null, DateTimeOffset? priorities = null, bool off = false, string repo = Repo) =>
        new() { Repo = repo, ReadAt = readAt ?? Noon - TimeSpan.FromMinutes(1), PrioritiesReadAt = off ? null : priorities ?? Noon - TimeSpan.FromMinutes(1), IssuesOff = off };

    [Fact]
    public void TheNodeFlyingInTheRepoReadsItElseTheLowestMachineName()
    {
        ReadShare.Reader("DE1", false, [("AA1", false), ("ZZ1", false)]).ShouldBe("AA1");
        ReadShare.Reader("DE1", true, [("AA1", false)]).ShouldBe("DE1", "the node flying in it first, whatever the names");
        ReadShare.Reader("DE1", false, [("ZZ1", true), ("AA1", false)]).ShouldBe("ZZ1");
        ReadShare.Reader("DE1", true, [("AA1", true)]).ShouldBe("AA1", "two fly: the lowest of them");
        ReadShare.Reader("de1", false, [("DE1", false)]).ShouldBe("de1", "names compare without case; a tie keeps this node");
        ReadShare.Reader("DE1", false, []).ShouldBe("DE1", "alone it is the reader");
    }

    [Fact]
    public void ARepoIsReadHereWhenThisNodeIsTheReaderOrNoPeerTracksIt()
    {
        RepoReadShare.Plan("DE1", [Repo], [], []).ShouldBe([new RepoReadPlan.ReadHere(Repo)]);
        RepoReadShare.Plan("DE1", [Repo], [], [Peer("ZZ1")]).ShouldBe([new RepoReadPlan.ReadHere(Repo)], "this node has the lower name");
        RepoReadShare.Plan("DE1", [Repo], [], [Peer("AA1", stamped: false)]).ShouldBe([new RepoReadPlan.ReadHere(Repo)], "a peer that tracks nothing of it is no reader");
        RepoReadShare.Plan("DE1", [Repo], [Repo], [Peer("AA1")]).ShouldBe([new RepoReadPlan.ReadHere(Repo)], "this node flies in it");
    }

    [Fact]
    public void ARepoIsLeftToThePeerThatReadsIt()
    {
        RepoReadShare.Plan("DE1", [Repo], [], [Peer("AA1")]).ShouldBe([new RepoReadPlan.Ask(Repo, "AA1")]);
        RepoReadShare.Plan("DE1", [Repo], [], [Peer("ZZ1", flying: true), Peer("AA1")]).ShouldBe([new RepoReadPlan.Ask(Repo, "ZZ1")], "the flying peer reads");
        var heldOnly = new PrReadPeer("AA1", new PullRequestsRow { ReadAt = Noon, PullRequests = [new PullRequestRow { Repo = Repo, Number = 5, Title = "t", Url = "u", Kind = PullRequestKind.Ready, Label = "Ready" }] }, []);
        RepoReadShare.Plan("DE1", [Repo], [], [heldOnly]).ShouldBe([new RepoReadPlan.Ask(Repo, "AA1")], "holding PRs of it counts as tracking it");
    }

    [Fact]
    public void TheReposAreDistinctAndInOrderAndEachGetsItsOwnReader()
    {
        var plans = RepoReadShare.Plan("DE1", ["b/two", "A/one", "B/TWO"], [], [Peer("AA1")]);
        plans.Select(p => p.Repo).ShouldBe(["A/one", "b/two"]);
    }

    [Fact]
    public void AReadYoungerThanTheBoundAndNewerThanTheOwnStandsIn()
    {
        RepoReadShare.Usable(Read(), Repo, Noon, Bound, null, null).ShouldBeTrue();
        RepoReadShare.Usable(Read(readAt: Noon - Bound + TimeSpan.FromSeconds(1)), Repo, Noon, Bound, null, null).ShouldBeTrue();
        RepoReadShare.Usable(Read(readAt: Noon - Bound), Repo, Noon, Bound, null, null).ShouldBeFalse("at the bound it is too old");
        RepoReadShare.Usable(Read(readAt: Noon - TimeSpan.FromHours(1)), Repo, Noon, Bound, null, null).ShouldBeFalse();
    }

    [Fact]
    public void AReadNoNewerThanTheOwnIsNotTaken()
    {
        var read = Read(readAt: Noon - TimeSpan.FromMinutes(5));
        RepoReadShare.Usable(read, Repo, Noon, Bound, Noon - TimeSpan.FromMinutes(6), null).ShouldBeTrue();
        RepoReadShare.Usable(read, Repo, Noon, Bound, Noon - TimeSpan.FromMinutes(5), null).ShouldBeFalse("the same time is no newer");
        RepoReadShare.Usable(read, Repo, Noon, Bound, Noon - TimeSpan.FromMinutes(4), null).ShouldBeFalse();
    }

    [Fact]
    public void AReadWhosePrioritiesWereReadBeforeAPrioritySetIsNotTaken()
    {
        var read = Read(priorities: Noon - TimeSpan.FromMinutes(5));
        RepoReadShare.Usable(read, Repo, Noon, Bound, null, Noon - TimeSpan.FromMinutes(6)).ShouldBeTrue();
        RepoReadShare.Usable(read, Repo, Noon, Bound, null, Noon - TimeSpan.FromMinutes(5)).ShouldBeTrue("read at the moment of the set is after it");
        RepoReadShare.Usable(read, Repo, Noon, Bound, null, Noon - TimeSpan.FromMinutes(4)).ShouldBeFalse();
        RepoReadShare.Usable(new RepoGitHubRead { Repo = Repo, ReadAt = Noon - TimeSpan.FromMinutes(1) }, Repo, Noon, Bound, null, null).ShouldBeFalse("no priorities read: not whole");
    }

    [Fact]
    public void ARepoWithIssuesOffNeedsNoPrioritiesAndAnotherReposReadIsNeverTaken()
    {
        RepoReadShare.Usable(Read(off: true), Repo, Noon, Bound, null, Noon).ShouldBeTrue();
        RepoReadShare.Usable(Read(repo: "SharpAstro/beta"), Repo, Noon, Bound, null, null).ShouldBeFalse();
        RepoReadShare.Usable(Read(repo: "sharpastro/ALPHA"), Repo, Noon, Bound, null, null).ShouldBeTrue("names compare without case");
    }
}
