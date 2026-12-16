using Pilot.Contracts;
using Pilot.Node.Designs;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The repo-relative design id is minted from GitHub (#1502): the next number after the highest any node wrote on the repo's design issues, claimed by the design's issue.
/// Two nodes (LE1 and SE1) share one fake GitHub; each has its own store in a temporary folder. No gh, git or network, and the clock is a fake.
/// </summary>
public sealed class DesignIdMintTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2dmi-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly TimerTime _time = new(new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeGitHub _github = new();
    private readonly string _tianwen;

    public DesignIdMintTests()
    {
        _tianwen = Clone("tianwen", github: true);
        Clone("scratch", github: false);
    }

    public void Dispose()
    {
        TestDirs.DeleteTree(_root);
    }

    private string Clone(string name, bool github)
    {
        var path = Path.Combine(_root, "repos", name);
        Directory.CreateDirectory(Path.Combine(path, ".git"));
        File.WriteAllText(Path.Combine(path, ".git", "config"), github ? $"[remote \"origin\"]\n\turl = https://github.com/SharpAstro/{name}.git\n" : "");
        File.WriteAllText(Path.Combine(path, "PILOT.md"), "rules");
        return path;
    }

    private sealed record Node(string Name, DesignStore Store, DesignSync Sync, NodeState State);

    private Node NodeOf(string name)
    {
        var data = Path.Combine(_root, "data-" + name);
        var options = new NodeOptions(Path.Combine(_root, name + ".sock"), data, RepoRootsGiven: [Path.Combine(_root, "repos")]);
        var store = new DesignStore(data, _time);
        var state = new NodeState(new InMemoryJournal(), _time);
        return new Node(name, store, new DesignSync(store, new RepoCatalog(state, options), _github, _time, name) { IssuesOff = new(_time) }, state);
    }

    /// <summary>A tianwen design made on the node, given its repo id as the design verbs do.</summary>
    private static async Task<DesignRow> MadeAsync(Node node, string? repo = "tianwen", string title = "Disk alert")
    {
        var row = node.Store.New(repo, title, "Let the owner set a threshold");
        return await node.Sync.TryMintAsync(row.Id, Ct);
    }

    /// <summary>Another node's claim on <paramref name="repoId"/>, as an issue of the repo (open or closed).</summary>
    private int Claimed(string repoId, string node = "ZZ9", string design = "DSN-1", bool open = true)
    {
        var made = _github.AddIssue(_tianwen, $"Design {repoId}: x", null, open, DesignIssueDocument.ClaimBlock(design, repoId, node, "x"));
        _github.SetIssueLabels(made.Number, DesignSyncText.Label);
        return made.Number;
    }

    private string? IdOnIssue(int number) => DesignIssueDocument.Meta(_github.IssueNowAsync(_tianwen, number, Ct).Result?.Body)?.RepoId;

    private static string RepoIdOf(DesignStore store, string id) => store.Find(id).ShouldNotBeNull().RepoId.ShouldNotBeNull();

    [Fact]
    public async Task TwoNodesMakingTianwenDesignsInTurnNeverShareAnId()
    {
        var le1 = NodeOf("LE1");
        var se1 = NodeOf("SE1");

        var ids = new[]
        {
            (await MadeAsync(le1)).RepoId, (await MadeAsync(se1)).RepoId, (await MadeAsync(le1)).RepoId, (await MadeAsync(se1)).RepoId,
        };

        ids.ShouldBe(["TIA-DSN1", "TIA-DSN2", "TIA-DSN3", "TIA-DSN4"]);
        le1.Store.Find("TIA-DSN3").ShouldNotBeNull().Id.ShouldBe("DSN-2", "the local key stays the node's own counter");
        se1.Store.Find("TIA-DSN2").ShouldNotBeNull().Id.ShouldBe("DSN-1");
    }

    [Fact]
    public async Task EachIdIsNumberedAfterTheHighestOnTheRepoIncludingClosedIssuesAndOtherPrefixes()
    {
        Claimed("TIA-DSN4", open: false);
        Claimed("DAL-DSN7", open: true);
        var le1 = NodeOf("LE1");

        (await MadeAsync(le1)).RepoId.ShouldBe("TIA-DSN8", "closed issues count, and so does a number another prefix wrote");
        _github.AllLabelledCalls.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task TwoNodesMintingAtOnceInterleavedNeverShareAnIdAndTheLowerIssueWins()
    {
        var le1 = NodeOf("LE1");
        var se1 = NodeOf("SE1");
        var first = le1.Store.New("tianwen", "Disk alert", "a");
        var second = se1.Store.New("tianwen", "Night list", "b");
        // LE1 has read the list (nothing there yet) when SE1 mints in full: LE1 then claims the same number, with the higher issue.
        var calls = 0;
        var inside = false;
        _github.OnDesignCall = async _ =>
        {
            if (inside || ++calls != 2)
            {
                return;
            }
            inside = true;
            try
            {
                await se1.Sync.TryMintAsync(second.Id, Ct);
            }
            finally
            {
                inside = false;
            }
        };

        var minted = await le1.Sync.TryMintAsync(first.Id, Ct);

        RepoIdOf(se1.Store, second.Id).ShouldBe("TIA-DSN1");
        minted.RepoId.ShouldBe("TIA-DSN2", "its claim found a lower-numbered issue holding TIA-DSN1 and took the next");
        IdOnIssue(minted.IssueNumber.ShouldNotBeNull()).ShouldBe("TIA-DSN2", "the issue was edited to hold it");
        IdOnIssue(se1.Store.Find(second.Id).ShouldNotBeNull().IssueNumber.ShouldNotBeNull()).ShouldBe("TIA-DSN1");
    }

    [Fact]
    public async Task AClaimMakesTheDesignsIssueWithTheIdInItsTitleAndMeta()
    {
        var le1 = NodeOf("LE1");

        var row = await MadeAsync(le1);

        var issue = (await _github.IssueNowAsync(_tianwen, row.IssueNumber.ShouldNotBeNull(), Ct)).ShouldNotBeNull();
        issue.Title.ShouldBe("Design TIA-DSN1: Disk alert");
        issue.Labels.ShouldNotBeNull().ShouldContain(DesignSyncText.Label);
        var meta = DesignIssueDocument.Meta(issue.Body).ShouldNotBeNull();
        meta.RepoId.ShouldBe("TIA-DSN1");
        meta.Node.ShouldBe("LE1");
        meta.Design.ShouldBe(row.Id);
        row.IssueRepo.ShouldBe("SharpAstro/tianwen");
    }

    [Fact]
    public async Task APublishWritesIntoTheClaimIssueAndKeepsTheIdInItsMeta()
    {
        var le1 = NodeOf("LE1");
        var row = await MadeAsync(le1);
        Published(le1.Store, row.Id, 1);

        await le1.Sync.SyncAsync(row.Id, Ct);

        _github.IssuesCreated.Count.ShouldBe(1, "the claim issue is the design's issue: no second one");
        var after = le1.Store.Find(row.Id).ShouldNotBeNull();
        after.SyncedVersion.ShouldBe(1);
        var meta = DesignIssueDocument.Meta((await _github.IssueNowAsync(_tianwen, after.IssueNumber.ShouldNotBeNull(), Ct)).ShouldNotBeNull().Body).ShouldNotBeNull();
        meta.Version.ShouldBe(1);
        meta.RepoId.ShouldBe("TIA-DSN1");
    }

    [Fact]
    public async Task TheMigrationGivesEachNodesLegacyDesignAnIdOldestMadeFirstAndWritesItIntoItsIssue()
    {
        var le1 = NodeOf("LE1");
        var se1 = NodeOf("SE1");
        var newer = Legacy(le1, "Newer on LE1");
        var older = Legacy(le1, "Older on LE1");
        le1.Store.Update(newer.Id, r => r with { At = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero) });
        le1.Store.Update(older.Id, r => r with { At = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero) });
        var other = Legacy(se1, "Legacy on SE1");
        newer.Id.ShouldBe("DSN-1");
        other.Id.ShouldBe("DSN-1");

        await le1.Sync.SweepAsync(Ct);
        await se1.Sync.SweepAsync(Ct);

        RepoIdOf(le1.Store, older.Id).ShouldBe("TIA-DSN1", "the oldest made on LE1 goes first");
        RepoIdOf(le1.Store, newer.Id).ShouldBe("TIA-DSN2");
        RepoIdOf(se1.Store, other.Id).ShouldBe("TIA-DSN3", "SE1's DSN-1 is another design than LE1's");
        foreach (var (node, design) in new[] { (le1, older), (le1, newer), (se1, other) })
        {
            var held = node.Store.Find(design.Id).ShouldNotBeNull();
            IdOnIssue(held.IssueNumber.ShouldNotBeNull()).ShouldBe(held.RepoId, "the id is in the issue's meta");
            (await _github.IssueNowAsync(_tianwen, held.IssueNumber.ShouldNotBeNull(), Ct)).ShouldNotBeNull().Title.ShouldBe($"Design {held.RepoId}: {held.Title}");
            node.Store.Find(held.RepoId.ShouldNotBeNull()).ShouldNotBeNull().Id.ShouldBe(design.Id);
            node.Store.Find("DSN-1").ShouldNotBeNull("the local key still answers");
        }
        le1.Store.Find("DSN-1").ShouldNotBeNull().RepoId.ShouldBe("TIA-DSN2");
        se1.Store.Find("DSN-1").ShouldNotBeNull().RepoId.ShouldBe("TIA-DSN3");
    }

    [Fact]
    public async Task ADesignWhoseRecordLostItsIdTakesBackTheOneItsOwnIssueNames()
    {
        var le1 = NodeOf("LE1");
        var row = await MadeAsync(le1);
        await MadeAsync(NodeOf("SE1"));
        le1.Store.Update(row.Id, r => r with { RepoId = null });
        var issues = _github.IssuesCreated.Count;
        var edits = _github.Edits.Count;

        await le1.Sync.SweepAsync(Ct);

        RepoIdOf(le1.Store, row.Id).ShouldBe("TIA-DSN1");
        _github.IssuesCreated.Count.ShouldBe(issues);
        _github.Edits.Count.ShouldBe(edits, "nothing is written: the issue already holds it");
    }

    [Fact]
    public async Task AnInterruptedClaimOnAnIdALowerIssueHoldsIsNotTakenBackAndTheSweepGivesTheNextId()
    {
        var le1 = NodeOf("LE1");
        var se1 = NodeOf("SE1");
        var winner = await MadeAsync(se1);
        winner.RepoId.ShouldBe("TIA-DSN1");
        var row = await MadeAsync(le1);
        // LE1's claim was cut short after its issue was made with TIA-DSN1, an id SE1's lower issue holds; the record never got it.
        var now = (await _github.IssueNowAsync(_tianwen, row.IssueNumber.ShouldNotBeNull(), Ct)).ShouldNotBeNull();
        (await _github.EditIssueAsync(_tianwen, now.Number, "Design TIA-DSN1: Disk alert", DesignIssueDocument.ClaimBlock(row.Id, "TIA-DSN1", "LE1", row.Title), now.UpdatedAt, Ct)).ShouldBeTrue();
        le1.Store.Update(row.Id, r => r with { RepoId = null });

        await le1.Sync.SweepAsync(Ct);

        RepoIdOf(le1.Store, row.Id).ShouldBe("TIA-DSN2", "the rival's lower issue keeps TIA-DSN1");
        IdOnIssue(row.IssueNumber.ShouldNotBeNull()).ShouldBe("TIA-DSN2", "the issue was rewritten to the next number");
        IdOnIssue(winner.IssueNumber.ShouldNotBeNull()).ShouldBe("TIA-DSN1");
    }

    [Fact]
    public async Task ADesignWithNoRepoOrARepoNotOnGitHubStaysLocalWithNoGitHubCall()
    {
        var le1 = NodeOf("LE1");
        var calls = 0;
        _github.OnDesignCall = _ =>
        {
            calls++;
            return Task.CompletedTask;
        };

        var none = await MadeAsync(le1, repo: null);
        var local = await MadeAsync(le1, repo: "scratch");
        var unknown = await MadeAsync(le1, repo: "nowhere");
        (await le1.Sync.MadeAnswerAsync(none, Ct)).ShouldBe("DSN-1");
        calls.ShouldBe(0, "making a design asks GitHub nothing when it has no repo there");

        await le1.Sync.SweepAsync(Ct);

        new[] { none.Id, local.Id, unknown.Id }.ShouldBe(["DSN-1", "DSN-2", "DSN-3"]);
        le1.Store.List().ShouldAllBe(d => d.RepoId == null);
        _github.AllLabelledCalls.ShouldBe(0);
        _github.IssuesCreated.ShouldBeEmpty();
        _github.IssueNowCalls.ShouldBe(0);
    }

    [Fact]
    public async Task ADesignMadeWhileGitHubCannotAnswerIsLocalUntilTheNextSweepMintsIt()
    {
        var le1 = NodeOf("LE1");
        var row = le1.Store.New("tianwen", "Disk alert", "a");
        _github.DesignCallsFail = "gh is down";

        var told = await le1.Sync.MadeAnswerAsync(row, Ct);

        told.ShouldBe("DSN-1 (its repo id follows when GitHub answers)");
        le1.Store.Find(row.Id).ShouldNotBeNull().RepoId.ShouldBeNull();

        _github.DesignCallsFail = null;
        await le1.Sync.SweepAsync(Ct);
        RepoIdOf(le1.Store, row.Id).ShouldBe("TIA-DSN1");
    }

    [Fact]
    public async Task AGitHubThatNeverAnswersEndsAtTheDeadlineAndTheDesignStaysLocal()
    {
        var le1 = NodeOf("LE1");
        var row = le1.Store.New("tianwen", "Disk alert", "a");
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.OnDesignCall = async ct =>
        {
            reached.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };

        var told = le1.Sync.MadeAnswerAsync(row, Ct);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await _time.WhenWaiting(1);
        _time.Advance(le1.Sync.Deadline);

        (await told.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBe("DSN-1 (its repo id follows when GitHub answers)");
        le1.Store.Find(row.Id).ShouldNotBeNull().RepoId.ShouldBeNull();
    }

    [Fact]
    public async Task LinkingADesignWithNoIdToAnIssueMintsItOnThatRepoAndWritesItIntoTheIssue()
    {
        var le1 = NodeOf("LE1");
        Claimed("TIA-DSN2");
        var row = le1.Store.New(null, "Disk alert", "a");
        var issue = _github.AddIssue(_tianwen, "Disk alerts need a threshold", null, body: "People's own words.");

        var told = await le1.Sync.LinkAsync(row.Id, "tianwen", issue.Number, Ct);

        RepoIdOf(le1.Store, row.Id).ShouldBe("TIA-DSN3");
        told.ShouldContain("TIA-DSN3");
        var now = (await _github.IssueNowAsync(_tianwen, issue.Number, Ct)).ShouldNotBeNull();
        now.Title.ShouldBe("Disk alerts need a threshold", "a person's title is kept");
        now.Body.ShouldContain("People's own words.");
        DesignIssueDocument.Meta(now.Body).ShouldNotBeNull().RepoId.ShouldBe("TIA-DSN3");
        _github.IssuesCreated.ShouldBeEmpty("the linked issue is the claim");
    }

    [Fact]
    public async Task SE1sMirrorOfLE1sPublishedDesignIsFoundByItsRepoId()
    {
        var le1 = NodeOf("LE1");
        var se1 = NodeOf("SE1");
        var row = await MadeAsync(le1);
        Published(le1.Store, row.Id, 1);
        await le1.Sync.SyncAsync(row.Id, Ct);

        await se1.Sync.MirrorAsync(Ct);

        var mirrored = se1.Store.Find(row.RepoId.ShouldNotBeNull()).ShouldNotBeNull();
        mirrored.Id.ShouldStartWith("GH-SharpAstro-tianwen-");
        mirrored.MadeOn.ShouldBe("LE1");
        mirrored.RepoId.ShouldBe("TIA-DSN1");
        se1.Store.Find("DSN-1").ShouldBeNull();
    }

    [Fact]
    public async Task AClaimIsNotMirroredAsADesignBeforeAnythingIsPublished()
    {
        var le1 = NodeOf("LE1");
        var se1 = NodeOf("SE1");
        await MadeAsync(le1);

        await se1.Sync.MirrorAsync(Ct);

        se1.Store.List().ShouldBeEmpty();
    }

    [Fact]
    public async Task DesignNewInARepoAnswersWithTheRepoIdAndAGitHubThatIsDownWithTheLocalKey()
    {
        var le1 = NodeOf("LE1");
        var commands = new DesignCommands(le1.State, le1.Store, sync: le1.Sync);
        var request = new CommandRequest { Verb = Verbs.DesignNew, Target = Verbs.NodeTarget, Args = ["tianwen", "", "a night list"], Who = "gui" };
        DesignCommands.NewNeedsGitHub(request).ShouldBeTrue();
        DesignCommands.NewNeedsGitHub(request with { Args = ["", "", "a night list"] }).ShouldBeFalse("no repo: nothing to ask GitHub");

        (await commands.NewAsync(request, Ct)).Made.ShouldBe("TIA-DSN1 (DSN-1)");
        _github.DesignCallsFail = "gh is down";
        (await commands.NewAsync(request, Ct)).Made.ShouldBe("DSN-2 (its repo id follows when GitHub answers)");
    }

    /// <summary>A design made before ids were minted: a repo, an issue whose meta holds no id, and a published version on it.</summary>
    private DesignRow Legacy(Node node, string title)
    {
        var row = node.Store.New("tianwen", title, "a");
        var made = _github.AddIssue(_tianwen, $"Design: {title}", null);
        _github.SetIssueLabels(made.Number, DesignSyncText.Label);
        // The block of a version an older release wrote: version 1 and no id.
        var body = DesignIssueDocument.Block(row.Id, new DesignDocument(title, "", []), 1, "first", node.Name, "SharpAstro/tianwen", made.Number, []);
        _github.ChangeElsewhere(_tianwen, made.Number, i => i with { Body = body });
        Published(node.Store, row.Id, 1);
        return node.Store.Update(row.Id, r => r with { IssueRepo = "SharpAstro/tianwen", IssueNumber = made.Number, SyncedVersion = 1 });
    }

    private static void Published(DesignStore store, string id, int number)
    {
        var folder = Path.Combine(store.FolderOf(id), "versions", "v" + number);
        Directory.CreateDirectory(Path.Combine(folder, "screens"));
        Directory.CreateDirectory(Path.Combine(folder, "renders"));
        File.WriteAllText(Path.Combine(folder, "DESIGN.md"), "# Disk alert\n\n**Objective:** Lets the owner set a threshold.\n");
        File.WriteAllText(Path.Combine(folder, "prototype.json"), "{\"width\":1280,\"height\":720,\"entry\":\"home\",\"screens\":[]}");
        File.WriteAllText(Path.Combine(folder, "screens", "home.json"), "{\"id\":\"home\"}");
        store.Update(id, r => r with
        {
            Current = number,
            Versions = number,
            Why = "first",
            History = [.. r.History, new DesignVersionRow { Number = number, Why = "first", At = new DateTimeOffset(2026, 12, 14, 9, number, 0, TimeSpan.Zero) }],
        });
    }
}
