using System.Text;
using Pilot.Contracts;
using Pilot.Node.Designs;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A published design version is kept on its GitHub issue (PIL1171), on the fake IGitHub and temporary folders: no gh and no network. Versions are laid out by hand
/// under <c>versions/</c> as a publish leaves them, since the sync only reads them.
/// </summary>
public sealed class DesignSyncTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2dsy-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly TimerTime _time = new(new DateTimeOffset(2026, 11, 19, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeGitHub _github = new();
    private readonly string _repo;

    public DesignSyncTests()
    {
        // One clone of SharpAstro/pilot, with the PILOT.md that makes the node track it.
        _repo = Path.Combine(_root, "repos", "pilot");
        Directory.CreateDirectory(Path.Combine(_repo, ".git"));
        File.WriteAllText(Path.Combine(_repo, ".git", "config"), "[remote \"origin\"]\n\turl = https://github.com/SharpAstro/pilot.git\n");
        File.WriteAllText(Path.Combine(_repo, "PILOT.md"), "rules");
    }

    public void Dispose()
    {
        TestDirs.DeleteTree(_root);
    }

    /// <summary>One node: its store, and the sync of it named <paramref name="node"/>.</summary>
    private sealed record Node(DesignStore Store, DesignSync Sync);

    /// <summary>A second tracked clone, of SharpAstro/<paramref name="name"/>, as the constructor makes the first.</summary>
    private string SecondClone(string name)
    {
        var path = Path.Combine(_root, "repos", name);
        Directory.CreateDirectory(Path.Combine(path, ".git"));
        File.WriteAllText(Path.Combine(path, ".git", "config"), $"[remote \"origin\"]\n\turl = https://github.com/SharpAstro/{name}.git\n");
        File.WriteAllText(Path.Combine(path, "PILOT.md"), "rules");
        return path;
    }

    private int LabelledListsOf(string path) => _github.LabelledCallsOf.TryGetValue(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), out var n) ? n : 0;

    private Node NodeOf(string node, Func<string, (DateTimeOffset At, MilestoneIssue[] Issues)?>? openIssues = null, Func<Task>? watchRead = null)
    {
        var data = Path.Combine(_root, "data-" + node);
        var options = new NodeOptions(Path.Combine(_root, node + ".sock"), data, RepoRootsGiven: [Path.Combine(_root, "repos")]);
        var store = new DesignStore(data, _time);
        var state = new NodeState(new InMemoryJournal(), _time);
        return new Node(store, new DesignSync(store, new RepoCatalog(state, options), _github, _time, node) { IssuesOff = new(_time), OpenIssues = openIssues, WatchRead = watchRead });
    }

    private const string Document = """
        # Disk alert

        **Objective:** Lets the owner set how little free space rings a card.

        ## Threshold

        **Objective:** Shows the setting before a change.

        ```screen id=home size=Phone
        The dialog on a phone
        ```

        Notes of the cell.

        """;

    /// <summary>Makes version <paramref name="number"/> of <paramref name="id"/> as a publish does, and puts it on the record.</summary>
    private static void Published(DesignStore store, string id, int number, string why)
    {
        var folder = Path.Combine(store.FolderOf(id), "versions", "v" + number);
        Directory.CreateDirectory(Path.Combine(folder, "screens"));
        Directory.CreateDirectory(Path.Combine(folder, "renders"));
        File.WriteAllText(Path.Combine(folder, "DESIGN.md"), Document + $"\nVersion {number}.\n");
        File.WriteAllText(Path.Combine(folder, "prototype.json"), "{\"width\":1280,\"height\":720,\"entry\":\"home\",\"screens\":[]}");
        File.WriteAllText(Path.Combine(folder, "screens", "home.json"), "{\"id\":\"home\"}");
        File.WriteAllBytes(Path.Combine(folder, "renders", "home.png"), Png);
        store.Update(id, r => r with
        {
            Current = number,
            Versions = number,
            Why = why,
            History = [.. r.History, new DesignVersionRow { Number = number, Why = why, At = new DateTimeOffset(2026, 11, 19, 9, number, 0, TimeSpan.Zero) }],
        });
    }

    private DesignRow Made(Node node, string? repo = "pilot") => node.Store.New(repo, "Disk alert", "Let the owner set a threshold");

    /// <summary>
    /// A repo GitHub says has issues disabled is asked once and then left alone for a day (#1763: 348 failed lists in 4 days for one such repo on SE1),
    /// while the other tracked repo is read every round, and the skip is logged once.
    /// </summary>
    [Fact]
    public async Task ARepoWithIssuesDisabledIsAskedOnceAndNotAgainForADay()
    {
        var off = SecondClone("tianwen");
        _github.IssuesDisabledOf[Path.TrimEndingDirectorySeparator(Path.GetFullPath(off))] = 0;
        var log = new StringWriter();
        var node = NodeOf("SE2");
        node.Sync.Error = log;

        await node.Sync.MirrorAsync(Ct);
        LabelledListsOf(off).ShouldBe(1);
        LabelledListsOf(_repo).ShouldBe(1);

        for (var round = 0; round < 5; round++)
        {
            _time.Advance(node.Sync.MirrorEvery);
            await node.Sync.MirrorAsync(Ct);
        }
        LabelledListsOf(off).ShouldBe(1, "not asked again within the day");
        LabelledListsOf(_repo).ShouldBe(6, "the other repo is read every round");

        _time.Advance(node.Sync.IssuesOff.For);
        await node.Sync.MirrorAsync(Ct);
        LabelledListsOf(off).ShouldBe(2, "asked again once the day is over");
        LabelledListsOf(_repo).ShouldBe(7);

        var lines = log.ToString().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Count(l => l.Contains("tianwen has issues disabled", StringComparison.Ordinal) && l.Contains("24 h", StringComparison.Ordinal)).ShouldBe(2, "once per answer");
        lines.ShouldNotContain(l => l.Contains("could not be read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMirrorAsksNothingOfARepoTheSharedRecordHasOff()
    {
        var off = SecondClone("tianwen");
        var node = NodeOf("SE2");
        node.Sync.IssuesOff.Noted("SharpAstro/tianwen", "the 'SharpAstro/tianwen' repository has disabled issues").ShouldBeTrue();

        await node.Sync.MirrorAsync(Ct);

        LabelledListsOf(off).ShouldBe(0);
        LabelledListsOf(_repo).ShouldBe(1);
    }

    [Fact]
    public async Task TheFirstPublishMakesALabelledIssueWritesTheFolderThroughAPrAndWritesTheBodyAndAComment()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "first screen");

        await de1.Sync.SyncAsync(design.Id, Ct);

        var row = de1.Store.Find(design.Id).ShouldNotBeNull();
        row.SyncError.ShouldBeNull();
        row.SyncedVersion.ShouldBe(1);
        row.IssueRepo.ShouldBe("SharpAstro/pilot");
        var issue = row.IssueNumber.ShouldNotBeNull();
        _github.IssuesCreated.Count.ShouldBe(1);
        _github.IssueLabels[issue].ContainsKey("pilot: design").ShouldBeTrue();

        // One commit of docs/designs/<issue>/ on designs/<issue>, made from the default branch (pilot#1782), its message the why, holding the version's files.
        var commit = _github.FolderCommits.Single();
        commit.Branch.ShouldBe($"designs/{issue}");
        commit.Continued.ShouldBeFalse();
        commit.Folder.ShouldBe($"docs/designs/{issue}");
        commit.Message.ShouldBe("first screen");
        commit.Paths.ShouldBe(["DESIGN.md", "prototype.json", "renders/home.png", "screens/home.json"]);

        // A PR from that branch into the default branch, naming the issue.
        var pr = _github.Created.Single();
        pr.Branch.ShouldBe($"designs/{issue}");
        pr.Base.ShouldBe("main");
        pr.Title.ShouldBe("Design: Disk alert");
        pr.Body.ShouldContain($"#{issue}");
        pr.Body.ShouldContain($"docs/designs/{issue}/");

        // The document between the markers, each frame its render's raw link at the version's commit, and the meta line naming that commit and folder.
        var body = (await _github.IssueNowAsync(_repo, issue, Ct)).ShouldNotBeNull().Body;
        body.ShouldContain("<!-- pilot:design -->");
        body.ShouldContain("<!-- /pilot:design -->");
        body.ShouldContain($"![The dialog on a phone](https://github.com/SharpAstro/pilot/blob/commit1/docs/designs/{issue}/renders/home.png?raw=true)");
        body.ShouldNotContain($"design/{issue}/");
        var meta = DesignIssueDocument.Meta(body);
        meta.ShouldNotBeNull();
        meta.Commit.ShouldBe("commit1");
        meta.Folder.ShouldBe($"docs/designs/{issue}");
        body.ShouldContain("Shows the setting before a change.");
        _github.IssueComments.ToArray().ShouldBe([(issue, "v1: first screen")]);
        row.History.Single().SyncedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task ALinkedIssueKeepsTheRestOfItsBodyAndTakesNoSecondIssue()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        var issue = _github.AddIssue(_repo, "Disk alerts", null, body: "What the people wrote.\n\nA second paragraph.");

        (await de1.Sync.LinkAsync(design.Id, "SharpAstro/pilot", issue.Number, Ct)).ShouldContain($"SharpAstro/pilot#{issue.Number}");
        _github.IssueLabels[issue.Number].ContainsKey("pilot: design").ShouldBeTrue();

        Published(de1.Store, design.Id, 1, "first");
        await de1.Sync.SyncAsync(design.Id, Ct);
        Published(de1.Store, design.Id, 2, "second");
        await de1.Sync.SyncAsync(design.Id, Ct);

        _github.IssuesCreated.ShouldBeEmpty();
        var body = (await _github.IssueNowAsync(_repo, issue.Number, Ct)).ShouldNotBeNull().Body;
        body.ShouldStartWith("What the people wrote.\n\nA second paragraph.");
        body.ShouldContain("Version 2.");
        body.ShouldNotContain("Version 1.");
        body.Split("<!-- pilot:design -->").Length.ShouldBe(2);
        _github.IssueComments.Select(c => c.Body).ToArray().ShouldBe(["v1: first", "v2: second"]);
        // The second version is one more commit on the open PR's branch, and no second PR.
        _github.FolderCommits.Select(c => (c.Message, c.Continued)).ToArray().ShouldBe([("first", false), ("second", true)]);
        _github.Created.Count.ShouldBe(1);
    }

    // Whoever opened an issue may edit its text for good, and what is typed there is read back as the owner's: a design is kept in an issue of the repo's own.
    [Fact]
    public async Task ADesignIsNotLinkedToAnIssueOfSomebodyWithNoSay()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        var issue = _github.AddIssue(_repo, "Disk alerts", null, body: "What somebody wrote.");
        _github.IssueWriters[issue.Number] = "NONE";

        (await Should.ThrowAsync<DesignException>(() => de1.Sync.LinkAsync(design.Id, "SharpAstro/pilot", issue.Number, Ct))).Message.ShouldContain("no say in the repo");

        de1.Store.Find(design.Id).ShouldNotBeNull().IssueNumber.ShouldBeNull();
        _github.IssueLabels.TryGetValue(issue.Number, out var labels);
        (labels?.ContainsKey("pilot: design") ?? false).ShouldBeFalse();
    }

    [Fact]
    public async Task AnotherNodesDesignIsReadFromAnIssueOfTheReposOwnAlone()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "first");
        await de1.Sync.SyncAsync(design.Id, Ct);
        var issue = de1.Store.Find(design.Id).ShouldNotBeNull().IssueNumber.ShouldNotBeNull();
        var (se1, le1) = (NodeOf("SE1"), NodeOf("LE1"));

        await se1.Sync.MirrorAsync(Ct);
        _github.IssueWriters[issue] = "CONTRIBUTOR";
        await le1.Sync.MirrorAsync(Ct);

        se1.Store.List().ShouldHaveSingleItem();
        le1.Store.List().ShouldBeEmpty();
    }

    [Fact]
    public async Task LinkingAnIssueThatKeepsAnotherDesignIsRefusedAndItsBodyIsLeftAlone()
    {
        // R1.10 of the review: one issue keeps one design. A link to an issue holding another design's block (this node's or another's) is refused, never written over.
        var de1 = NodeOf("DE1");
        var first = Made(de1);
        Published(de1.Store, first.Id, 1, "first");
        await de1.Sync.SyncAsync(first.Id, Ct);
        var issue = de1.Store.Find(first.Id).ShouldNotBeNull().IssueNumber.ShouldNotBeNull();
        var body = (await _github.IssueNowAsync(_repo, issue, Ct)).ShouldNotBeNull().Body;

        var second = Made(de1);
        var refused = await Should.ThrowAsync<DesignException>(() => de1.Sync.LinkAsync(second.Id, "pilot", issue, Ct));
        refused.Message.ShouldContain($"already keeps {first.Id}");
        de1.Store.Find(second.Id).ShouldNotBeNull().IssueNumber.ShouldBeNull();

        var de2 = NodeOf("DE2");
        var theirs = Made(de2);
        (await Should.ThrowAsync<DesignException>(() => de2.Sync.LinkAsync(theirs.Id, "pilot", issue, Ct))).Message.ShouldContain("one issue keeps one design");
        (await _github.IssueNowAsync(_repo, issue, Ct)).ShouldNotBeNull().Body.ShouldBe(body);

        // Linking a design again to its own issue is fine.
        (await de1.Sync.LinkAsync(first.Id, "pilot", issue, Ct)).ShouldContain($"#{issue}");
    }

    [Fact]
    public async Task AWriteThatFailsSaysItsOwnReasonNotThatGitHubDidNotAnswer()
    {
        // R1.11 of the review: 'GitHub did not answer' is for a try that ran out of time only; a missing issue says so.
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "first");
        de1.Store.Update(design.Id, r => r with { IssueRepo = "SharpAstro/pilot", IssueNumber = 404 });

        await de1.Sync.SyncAsync(design.Id, Ct);

        var line = de1.Store.Find(design.Id).ShouldNotBeNull().SyncError.ShouldNotBeNull();
        line.ShouldNotContain(DesignSyncText.NoAnswer);
        line.ShouldBe("Not synced: SharpAstro/pilot has no issue #404. v1 is saved on DE1 and will be sent again.");
    }

    [Theory]
    [InlineData("gh: HTTP 422: Validation Failed.\nhttps://docs.github.com/rest\n  stderr: more", "gh: HTTP 422: Validation Failed")]
    [InlineData("\r\n  the issue changed while its body was written.\r\n", "the issue changed while its body was written")]
    [InlineData("one line", "one line")]
    public void AFailureLineOnThePageIsTheFirstLineOfTheMessage(string message, string first)
    {
        // A gh failure can run to many lines; the page takes the first with words on it (the node's log keeps the whole).
        DesignSync.FirstLine(message).ShouldBe(first);
    }

    [Fact]
    public async Task LinkingAnIssueThatIsNotThereIsRefused()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);

        var refused = await Should.ThrowAsync<DesignException>(() => de1.Sync.LinkAsync(design.Id, "pilot", 99, Ct));

        refused.Message.ShouldContain("no issue #99");
        de1.Store.Find(design.Id).ShouldNotBeNull().IssueNumber.ShouldBeNull();
    }

    [Fact]
    public async Task AFailedWriteLeavesTheVersionSavedSaysWhyAndTheTimerSendsItAgain()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "first");
        _github.DesignCallsFail = "offline";

        await de1.Sync.SyncAsync(design.Id, Ct);

        var failed = de1.Store.Find(design.Id).ShouldNotBeNull();
        failed.Current.ShouldBe(1);
        failed.SyncedVersion.ShouldBeNull();
        failed.SyncError.ShouldBe("Not synced: offline. v1 is saved on DE1 and will be sent again.");
        _github.FolderCommits.ShouldBeEmpty();

        _github.DesignCallsFail = null;
        await de1.Sync.SweepAsync(Ct);

        var sent = de1.Store.Find(design.Id).ShouldNotBeNull();
        sent.SyncedVersion.ShouldBe(1);
        sent.SyncError.ShouldBeNull();
        _github.FolderCommits.Count.ShouldBe(1);
        _github.IssueComments.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AFailedTryNeverMakesASecondIssue()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "first");
        _github.OnDesignCall = _ => Task.CompletedTask;
        var calls = 0;
        _github.OnDesignCall = _ =>
        {
            // The issue is made on the first call; the commit (the second) fails.
            if (++calls == 2)
            {
                throw new FlightException("offline");
            }
            return Task.CompletedTask;
        };

        await de1.Sync.SyncAsync(design.Id, Ct);
        _github.OnDesignCall = null;
        await de1.Sync.SyncAsync(design.Id, Ct);

        _github.IssuesCreated.Count.ShouldBe(1);
        de1.Store.Find(design.Id).ShouldNotBeNull().SyncedVersion.ShouldBe(1);
    }

    [Fact]
    public async Task ATryThatTakesLongerThanItsDeadlineEndsAndIsSaidSo()
    {
        var de1 = NodeOf("DE1");
        de1.Sync.Deadline = TimeSpan.FromSeconds(30);
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "first");
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.OnDesignCall = async token =>
        {
            reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };

        var running = de1.Sync.SyncAsync(design.Id, Ct);
        await reached.Task;
        _time.Advance(TimeSpan.FromSeconds(31));
        await running;

        de1.Store.Find(design.Id).ShouldNotBeNull().SyncError.ShouldBe("Not synced: GitHub did not answer. v1 is saved on DE1 and will be sent again.");
        de1.Store.Find(design.Id).ShouldNotBeNull().SyncedVersion.ShouldBeNull();
    }

    [Fact]
    public async Task ADesignWithNoRepoIsKeptHereOnlyAndStoresNoSyncError()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1, repo: null);
        Published(de1.Store, design.Id, 1, "first");

        await de1.Sync.SyncAsync(design.Id, Ct);

        var row = de1.Store.Find(design.Id).ShouldNotBeNull();
        row.SyncError.ShouldBeNull();
        row.IssueNumber.ShouldBeNull();
        _github.IssuesCreated.ShouldBeEmpty();
        _github.FolderCommits.ShouldBeEmpty();
    }

    /// <summary>
    /// A version published after the design's PR merged starts the branch again from the default branch and opens a new PR (pilot#1782): going on from the old tip
    /// would carry the merged PR's commits into the next one.
    /// </summary>
    [Fact]
    public async Task AVersionPublishedAfterItsPrMergedStartsAgainFromTheDefaultBranchWithANewPr()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "first");
        await de1.Sync.SyncAsync(design.Id, Ct);
        _github.Pr.ShouldNotBeNull();
        _github.Pr = _github.Pr with { State = "MERGED" };

        Published(de1.Store, design.Id, 2, "second");
        await de1.Sync.SyncAsync(design.Id, Ct);

        de1.Store.Find(design.Id).ShouldNotBeNull().SyncedVersion.ShouldBe(2);
        _github.FolderCommits.Select(c => c.Continued).ToArray().ShouldBe([false, false]);
        _github.Created.Count.ShouldBe(2);
        var body = (await _github.IssueNowAsync(_repo, de1.Store.Find(design.Id).ShouldNotBeNull().IssueNumber.ShouldNotBeNull(), Ct)).ShouldNotBeNull().Body;
        DesignIssueDocument.Meta(body).ShouldNotBeNull().Commit.ShouldBe("commit2");
    }

    /// <summary>
    /// A version over a size limit is not written (pilot#1782): it would reach the default branch through its PR. Its line says what to do, and a round that finds it
    /// again leaves that line as it was; a smaller version published after it is sent, and the big one is passed over rather than holding it back.
    /// </summary>
    [Fact]
    public async Task AVersionOverTheSizeLimitIsNotWrittenItsLineSaysWhatToDoAndASmallerOneIsSent()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "big render");
        File.WriteAllBytes(Path.Combine(de1.Store.FolderOf(design.Id), "versions", "v1", "renders", "home.png"), new byte[600 * 1024]);

        await de1.Sync.SyncAsync(design.Id, Ct);

        var held = de1.Store.Find(design.Id).ShouldNotBeNull();
        held.SyncedVersion.ShouldBeNull();
        held.SyncError.ShouldBe("Not synced: render home.png is 600 KB, over the 500 KB a render may be. v1 stays on DE1; make the renders smaller and publish again.");
        _github.FolderCommits.ShouldBeEmpty();
        _github.Created.ShouldBeEmpty();
        _github.IssuesCreated.ShouldBeEmpty();

        var at = held.SyncErrorAt;
        _time.Advance(TimeSpan.FromMinutes(2));
        await de1.Sync.SweepAsync(Ct);
        de1.Store.Find(design.Id).ShouldNotBeNull().SyncErrorAt.ShouldBe(at, "the same line is not written again");

        Published(de1.Store, design.Id, 2, "smaller");
        await de1.Sync.SyncAsync(design.Id, Ct);

        var sent = de1.Store.Find(design.Id).ShouldNotBeNull();
        sent.SyncedVersion.ShouldBe(2);
        sent.SyncError.ShouldBeNull();
        _github.FolderCommits.Single().Message.ShouldBe("smaller");
        // The big one was passed over, never written; the smaller one is on the issue.
        sent.History.Single(v => v.Number == 1).SyncedAt.ShouldBeNull();
        sent.History.Single(v => v.Number == 2).SyncedAt.ShouldNotBeNull();
        _github.IssueComments.Select(c => c.Body).ToArray().ShouldBe(["v2: smaller"]);
    }

    /// <summary>A version whose files together pass the version limit, though each render is under its own, says so in its line.</summary>
    [Fact]
    public void AVersionOverTheTotalLimitSaysSoInItsLine() =>
        DesignSyncText.Oversized("home.png", 400 * 1024, 3200 * 1024, 3, "SE1")
            .ShouldBe("Not synced: v3 is 3200 KB, over the 3072 KB a version may be. v3 stays on SE1; make the renders smaller and publish again.");

    [Fact]
    public async Task ASecondNodeReadsTheDesignFromItsIssueAndHoldsItReadOnly()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "first screen");
        await de1.Sync.SyncAsync(design.Id, Ct);
        var issue = de1.Store.Find(design.Id).ShouldNotBeNull().IssueNumber.ShouldNotBeNull();

        var se2 = NodeOf("SE2");
        await se2.Sync.MirrorAsync(Ct);

        var read = se2.Store.List().Single();
        read.Id.ShouldBe($"GH-SharpAstro-pilot-{issue}");
        read.MadeOn.ShouldBe("DE1");
        read.IssueRepo.ShouldBe("SharpAstro/pilot");
        read.IssueNumber.ShouldBe(issue);
        read.Title.ShouldBe("Disk alert");
        read.Current.ShouldBe(1);
        read.Why.ShouldBe("first screen");
        var folder = Path.Combine(se2.Store.FolderOf(read.Id), "versions", "v1");
        File.ReadAllText(Path.Combine(folder, "DESIGN.md")).ShouldContain("Shows the setting before a change.");
        File.ReadAllBytes(Path.Combine(folder, "renders", "home.png")).ShouldBe(Png);
        File.Exists(Path.Combine(folder, "prototype.json")).ShouldBeTrue();
        File.Exists(Path.Combine(folder, "screens", "home.json")).ShouldBeTrue();

        // No typing, no draft, no designer: the store refuses each change.
        Should.Throw<DesignException>(() => se2.Store.Edit(read.Id, "objective", "", "New words")).Message.ShouldContain("made on DE1");
        Should.Throw<DesignException>(() => se2.Store.Draft(read.Id, replace: true)).Message.ShouldContain("made on DE1");
        Should.Throw<DesignException>(() => se2.Store.Brief(read.Id, "More")).Message.ShouldContain("made on DE1");
        Should.Throw<DesignException>(() => se2.Store.Publish(read.Id, "why")).Message.ShouldContain("made on DE1");

        // The node that made it does not read its own design back, and a read of the same version again keeps it as it is.
        await de1.Sync.MirrorAsync(Ct);
        de1.Store.List().Select(d => d.Id).ToArray().ShouldBe([design.Id]);
        var before = _github.IssueComments.Count;
        await se2.Sync.MirrorAsync(Ct);
        se2.Store.List().Length.ShouldBe(1);
        _github.IssueComments.Count.ShouldBe(before);
    }

    /// <summary>
    /// A design published before pilot#1782 names no commit or folder on its meta line, and its files are on its orphan branch <c>design/&lt;issue&gt;</c>: another node
    /// still reads it from there.
    /// </summary>
    [Fact]
    public async Task ADesignPublishedBeforeOnItsOrphanBranchIsStillReadFromIt()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "first screen");
        await de1.Sync.SyncAsync(design.Id, Ct);
        var issue = de1.Store.Find(design.Id).ShouldNotBeNull().IssueNumber.ShouldNotBeNull();

        // As an older node left it: no commit or folder on the meta line, nothing in a folder, the files on design/<issue>.
        var now = (await _github.IssueNowAsync(_repo, issue, Ct)).ShouldNotBeNull();
        var older = now.Body.Replace($",\"commit\":\"commit1\",\"folder\":\"docs/designs/{issue}\"", "", StringComparison.Ordinal);
        older.ShouldNotBe(now.Body);
        (await _github.EditIssueAsync(_repo, issue, now.Title, older, now.UpdatedAt, Ct)).ShouldBeTrue();
        _github.FolderCommitFiles.Clear();
        _github.Branches[(Path.GetFullPath(_repo), $"design/{issue}")] = new(new Dictionary<string, byte[]>
        {
            ["DESIGN.md"] = Encoding.UTF8.GetBytes(Document),
            ["prototype.json"] = Encoding.UTF8.GetBytes("{\"width\":1280,\"height\":720,\"entry\":\"home\",\"screens\":[]}"),
            ["renders/home.png"] = Png,
        }, StringComparer.Ordinal);

        var se2 = NodeOf("SE2");
        await se2.Sync.MirrorAsync(Ct);

        var read = se2.Store.List().Single();
        read.IssueNumber.ShouldBe(issue);
        File.ReadAllBytes(Path.Combine(se2.Store.FolderOf(read.Id), "versions", "v1", "renders", "home.png")).ShouldBe(Png);
    }

    [Fact]
    public async Task AnHtmlVersionKeepsItsScreensAndStylesheetThroughGitHubAndBack()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "html screens");
        var folder = Path.Combine(de1.Store.FolderOf(design.Id), "versions", "v1", "screens");
        File.WriteAllText(Path.Combine(folder, "page.html"), "<html><body><p>Hi</p></body></html>");
        File.WriteAllText(Path.Combine(folder, "style.css"), "body { background: #101010; }");
        await de1.Sync.SyncAsync(design.Id, Ct);
        de1.Store.Find(design.Id).ShouldNotBeNull().SyncError.ShouldBeNull();

        var se2 = NodeOf("SE2");
        await se2.Sync.MirrorAsync(Ct);

        var read = se2.Store.List().Single();
        var mirrored = Path.Combine(se2.Store.FolderOf(read.Id), "versions", "v1", "screens");
        File.ReadAllText(Path.Combine(mirrored, "page.html")).ShouldBe("<html><body><p>Hi</p></body></html>");
        File.ReadAllText(Path.Combine(mirrored, "style.css")).ShouldBe("body { background: #101010; }");
        File.Exists(Path.Combine(mirrored, "home.json")).ShouldBeTrue();
    }

    // #1503: the repo watch has read the repo's open issues (bodies and labels with them) within the mirror's round, so the second node
    // reads the design from that read and lists no labelled issues of its own; a read as old as the round, or none, is listed as before.
    [Fact]
    public async Task ASecondNodeReadsTheDesignFromTheRepoWatchsFreshReadWithNoListOfItsOwn()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "first screen");
        await de1.Sync.SyncAsync(design.Id, Ct);
        var issue = de1.Store.Find(design.Id).ShouldNotBeNull().IssueNumber.ShouldNotBeNull();
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_repo));
        var read = await _github.OpenMilestoneIssuesAsync(_repo, Ct);
        (DateTimeOffset, MilestoneIssue[])? Watched(TimeSpan age, string path) =>
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) == key ? (_time.GetUtcNow() - age, read) : null;
        var lists = _github.LabelledCalls;

        var se2 = NodeOf("SE2", path => Watched(TimeSpan.FromMinutes(5), path));
        await se2.Sync.MirrorAsync(Ct);

        se2.Store.List().ShouldHaveSingleItem().Id.ShouldBe($"GH-SharpAstro-pilot-{issue}");
        _github.LabelledCalls.ShouldBe(lists, "the watch's read stood for the labelled list");

        await NodeOf("SE3", path => Watched(TimeSpan.FromMinutes(10), path)).Sync.MirrorAsync(Ct);
        _github.LabelledCalls.ShouldBe(lists + 1);
        await NodeOf("SE4", _ => null).Sync.MirrorAsync(Ct);
        _github.LabelledCalls.ShouldBe(lists + 2);
    }

    // #1503: after a restart the mirror is not read until the repo watch's first pass is done, so its read stands for the labelled list;
    // the round that comes before it skips the mirror and a later round reads it.
    [Fact]
    public async Task TheMirrorWaitsForTheRepoWatchsFirstPass()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "first screen");
        await de1.Sync.SyncAsync(design.Id, Ct);
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_repo));
        var read = await _github.OpenMilestoneIssuesAsync(_repo, Ct);
        var watched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var se2 = NodeOf("SE2", path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) == key ? (_time.GetUtcNow(), read) : null, () => watched.Task);
        var lists = _github.LabelledCalls;

        await se2.Sync.SweepAsync(Ct);
        se2.Store.List().ShouldBeEmpty("no mirror before the watch's first pass");
        _github.LabelledCalls.ShouldBe(lists);

        watched.SetResult();
        await se2.Sync.SweepAsync(Ct);
        se2.Store.List().ShouldHaveSingleItem().MadeOn.ShouldBe("DE1");
        _github.LabelledCalls.ShouldBe(lists, "and the watch's read stood for the labelled list");
    }

    [Fact]
    public async Task ANewVersionOfAReadDesignIsKeptBesideTheOlderOne()
    {
        var de1 = NodeOf("DE1");
        var design = Made(de1);
        Published(de1.Store, design.Id, 1, "first");
        await de1.Sync.SyncAsync(design.Id, Ct);
        var se2 = NodeOf("SE2");
        await se2.Sync.MirrorAsync(Ct);

        Published(de1.Store, design.Id, 2, "second");
        await de1.Sync.SyncAsync(design.Id, Ct);
        await se2.Sync.MirrorAsync(Ct);

        var read = se2.Store.List().Single();
        read.Current.ShouldBe(2);
        read.History.Select(v => v.Number).ToArray().ShouldBe([1, 2]);
        Directory.Exists(Path.Combine(se2.Store.FolderOf(read.Id), "versions", "v1")).ShouldBeTrue();
        File.ReadAllText(Path.Combine(se2.Store.FolderOf(read.Id), "versions", "v2", "DESIGN.md")).ShouldContain("Version 2.");
    }

    [Fact]
    public void TheMetasRepoIdRoundTripsAndAnOldMetaWithoutOneStillReads()
    {
        var document = DesignDocument.Parse(Document);

        var with = DesignIssueDocument.Meta(DesignIssueDocument.Block("DSN-3", document, 1, "why", "DE1", "SharpAstro/pilot", 7, [], repoId: "PIL-DSN3"));
        var without = DesignIssueDocument.Meta(DesignIssueDocument.Block("DSN-3", document, 1, "why", "DE1", "SharpAstro/pilot", 7, []));

        with.ShouldNotBeNull().RepoId.ShouldBe("PIL-DSN3");
        without.ShouldNotBeNull().RepoId.ShouldBeNull();
    }

    [Fact]
    public void TheDocumentBlockCarriesWhatItHoldsAndWhereFrom()
    {
        var document = DesignDocument.Parse(Document);

        var block = DesignIssueDocument.Block("DSN-3", document, 4, "a why with --> in it", "DE1", "SharpAstro/pilot", 1171, ["renders/home.png"]);
        var meta = DesignIssueDocument.Meta("Text before.\n\n" + block + "\n\nText after.");

        meta.ShouldBe(new DesignIssueMeta("DE1", "DSN-3", 4, "a why with --> in it", "Disk alert"));
        DesignIssueDocument.Splice("Text before.\n\n" + block + "\n\nText after.", "<!-- pilot:design -->\nnew\n<!-- /pilot:design -->")
            .ShouldBe("Text before.\n\n<!-- pilot:design -->\nnew\n<!-- /pilot:design -->\n\nText after.");
        DesignIssueDocument.Meta("No block here.").ShouldBeNull();
    }

    [Fact]
    public void APathOutsideAVersionIsNotKeptFromABranch()
    {
        DesignStore.IsVersionFile("DESIGN.md").ShouldBeTrue();
        DesignStore.IsVersionFile("renders/home.png").ShouldBeTrue();
        DesignStore.IsVersionFile("screens/home.json").ShouldBeTrue();
        DesignStore.IsVersionFile("screens/home.html").ShouldBeTrue();
        DesignStore.IsVersionFile("screens/style.css").ShouldBeTrue();
        DesignStore.IsVersionFile("screens/other.css").ShouldBeFalse();
        DesignStore.IsVersionFile("screens/sub/style.css").ShouldBeFalse();
        DesignStore.IsVersionFile("screens/sub/home.html").ShouldBeFalse();
        DesignStore.IsVersionFile("screens/../style.css").ShouldBeFalse();
        DesignStore.IsVersionFile("style.css").ShouldBeFalse();
        DesignStore.IsVersionFile("../x.png").ShouldBeFalse();
        DesignStore.IsVersionFile("renders/../../x.png").ShouldBeFalse();
        DesignStore.IsVersionFile(".github/workflows/x.yml").ShouldBeFalse();
        DesignStore.IsVersionFile("renders/a/b.png").ShouldBeFalse();
        Encoding.UTF8.GetBytes("x").Length.ShouldBe(1);
    }
}
