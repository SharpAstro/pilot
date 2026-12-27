using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The file of the open PRs' heads the status line reads (#1809): what a watch read writes to <c>pr-heads.json</c>, its checks words, the
/// whole-file replacement and a write that fails. The clock is the test's, GitHub the fake, the data folder a temp one.
/// </summary>
public sealed class PrHeadsFileTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Noon = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2h-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose() => TestDirs.DeleteTree(_root);

    private static PullRequestRow Recorded(string name) =>
        PullRequestSearch.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PullRequests", name + ".json"))).PullRequests.Single();

    private string Clones(params (string Owner, string Name)[] clones)
    {
        var repos = Directory.CreateDirectory(Path.Combine(_root, "repos")).FullName;
        foreach (var (owner, name) in clones)
        {
            var git = Directory.CreateDirectory(Path.Combine(repos, name, ".git")).FullName;
            File.WriteAllText(Path.Combine(repos, name, RepoCatalog.MarkerFile), "rules");
            File.WriteAllText(Path.Combine(git, "config"), $"[remote \"origin\"]\n\turl = https://github.com/{owner}/{name}.git\n");
        }
        return repos;
    }

    private static PullRequestWatch Watch(string repos, FakeGitHub github, TimeProvider time, StringWriter log, string heads, NodeState? held = null)
    {
        var state = held ?? new NodeState(new InMemoryJournal(), TimeProvider.System);
        var watch = new PullRequestWatch(state, new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [repos])), github, time)
        {
            Machine = "DE1",
            Heads = new PrHeadsFile(heads) { Machine = "DE1" },
        };
        watch.Error = TextWriter.Synchronized(log);
        return watch;
    }

    private string HeadsFile => PrHeadsFile.FileIn(Path.Combine(_root, "data"));

    [Fact]
    public async Task AForksPrIsNotListedForABranchOfTheRepo()
    {
        var repos = Clones(("SharpAstro", "pilot"));
        var github = new FakeGitHub();
        github.PutPullRequest(Recorded("ready") with { Repo = "SharpAstro/pilot", Number = 22, Url = "https://github.com/SharpAstro/pilot/pull/22", Head = "feature/x", UpdatedAt = Noon });
        github.PutPullRequest(Recorded("ready") with { Repo = "SharpAstro/pilot", Number = 23, Url = "https://github.com/SharpAstro/pilot/pull/23", Head = "feature/x", UpdatedAt = Noon.AddHours(1), Fork = true });
        github.PutPullRequest(Recorded("ready") with { Repo = "SharpAstro/pilot", Number = 24, Url = "https://github.com/SharpAstro/pilot/pull/24", Head = "a-forks", Fork = true });
        var watch = Watch(repos, github, new TimerTime(Noon), new StringWriter(), HeadsFile);

        await watch.RefreshAsync(Ct);

        using var doc = JsonDocument.Parse(File.ReadAllBytes(HeadsFile));
        var heads = doc.RootElement.GetProperty("repos").GetProperty("SharpAstro/pilot").GetProperty("heads");
        heads.EnumerateObject().ShouldHaveSingleItem().Value.GetProperty("number").GetInt32().ShouldBe(22);
    }

    [Fact]
    public async Task AReadWritesTheVersionEachReposReadTimeAndEachHeadWithItsNumberUrlChecksAndLabelAndARepoWithNoPrHasEmptyHeads()
    {
        var repos = Clones(("SharpAstro", "pilot"), ("sebgod", "mercury"));
        var github = new FakeGitHub();
        github.PutPullRequest(Recorded("checks-running") with { Repo = "SharpAstro/pilot", Number = 21, Url = "https://github.com/SharpAstro/pilot/pull/21", Head = "flight/pil1" });
        github.PutPullRequest(Recorded("ready") with { Repo = "SharpAstro/pilot", Number = 22, Url = "https://github.com/SharpAstro/pilot/pull/22", Head = "feature/x" });
        var watch = Watch(repos, github, new TimerTime(Noon), new StringWriter(), HeadsFile);

        var row = (await watch.RefreshAsync(Ct)).ShouldNotBeNull();

        using var doc = JsonDocument.Parse(File.ReadAllBytes(HeadsFile));
        var root = doc.RootElement;
        root.GetProperty("version").GetInt32().ShouldBe(2);
        root.GetProperty("writtenAt").GetDateTimeOffset().ShouldBe(Noon);
        root.GetProperty("node").GetString().ShouldBe("DE1");
        var written = root.GetProperty("repos");
        foreach (var stamp in row.RepoReads)
        {
            var repo = written.GetProperty(stamp.Repo);
            repo.GetProperty("readAt").GetDateTimeOffset().ShouldBe(stamp.ReadAt);
            repo.GetProperty("readBy").GetString().ShouldBe("DE1");
        }
        written.EnumerateObject().Select(p => p.Name).ShouldBe(["sebgod/mercury", "SharpAstro/pilot"]);
        written.GetProperty("sebgod/mercury").GetProperty("heads").EnumerateObject().ShouldBeEmpty();

        var heads = written.GetProperty("SharpAstro/pilot").GetProperty("heads");
        var running = heads.GetProperty("flight/pil1");
        running.GetProperty("number").GetInt32().ShouldBe(21);
        running.GetProperty("url").GetString().ShouldBe("https://github.com/SharpAstro/pilot/pull/21");
        running.GetProperty("state").GetString().ShouldBe("open");
        running.GetProperty("checks").GetString().ShouldBe("pending");
        running.GetProperty("label").GetString().ShouldBe("Checks running 4/8");
        var ready = heads.GetProperty("feature/x");
        (ready.GetProperty("number").GetInt32(), ready.GetProperty("checks").GetString(), ready.GetProperty("label").GetString()).ShouldBe((22, "passing", "Ready"));
    }

    [Fact]
    public void TheChecksWordComesFromThePrsFacts()
    {
        PrHeadsFile.ChecksOf(Recorded("checks-failed")).ShouldBe("failing");
        PrHeadsFile.ChecksOf(Recorded("checks-running")).ShouldBe("pending");
        PrHeadsFile.ChecksOf(Recorded("ready")).ShouldBe("passing");
        var ready = Recorded("ready");
        PrHeadsFile.ChecksOf(ready with { ChecksDone = 0, ChecksTotal = 0 }).ShouldBe("none");
        PrHeadsFile.ChecksOf(ready with { Kind = PullRequestKind.AwaitingCheck }).ShouldBe("pending");
        PrHeadsFile.ChecksOf(ready with { ChecksDone = 3, ChecksTotal = 4 }).ShouldBe("pending");
        PrHeadsFile.ChecksOf(ready with { Kind = PullRequestKind.ChecksFailed, FailedCheck = null }).ShouldBe("failing");
        PrHeadsFile.ChecksOf(ready with { FailedCheck = "build" }).ShouldBe("failing");
    }

    [Fact]
    public async Task APrWithNoHeadIsSkippedAndTwoPrsFromOneHeadNameKeepTheMostRecentlyUpdated()
    {
        var repos = Clones(("SharpAstro", "pilot"));
        var github = new FakeGitHub();
        var older = Recorded("ready") with { Repo = "SharpAstro/pilot", Number = 31, Head = "dup", UpdatedAt = Noon.AddDays(-1) };
        github.PutPullRequests([older, older with { Number = 32, UpdatedAt = Noon }, older with { Number = 33, Head = null }]);
        var watch = Watch(repos, github, new TimerTime(Noon), new StringWriter(), HeadsFile);

        await watch.RefreshAsync(Ct);

        using var doc = JsonDocument.Parse(File.ReadAllBytes(HeadsFile));
        var heads = doc.RootElement.GetProperty("repos").GetProperty("SharpAstro/pilot").GetProperty("heads");
        heads.EnumerateObject().Select(p => p.Name).ShouldBe(["dup"]);
        heads.GetProperty("dup").GetProperty("number").GetInt32().ShouldBe(32);
    }

    [Fact]
    public async Task ASecondReadReplacesTheFileWholeAndLeavesNoTempBesideIt()
    {
        var repos = Clones(("SharpAstro", "pilot"));
        var github = new FakeGitHub();
        github.PutPullRequest(Recorded("ready") with { Repo = "SharpAstro/pilot", Head = "first" });
        var time = new TimerTime(Noon);
        var watch = Watch(repos, github, time, new StringWriter(), HeadsFile);

        await watch.RefreshAsync(Ct);
        time.Advance(TimeSpan.FromMinutes(1));
        github.PutPullRequests([Recorded("ready") with { Repo = "SharpAstro/pilot", Head = "second" }]);
        await watch.RefreshAsync(Ct);

        using var doc = JsonDocument.Parse(File.ReadAllBytes(HeadsFile));
        doc.RootElement.GetProperty("writtenAt").GetDateTimeOffset().ShouldBe(Noon.AddMinutes(1));
        doc.RootElement.GetProperty("repos").GetProperty("SharpAstro/pilot").GetProperty("heads").EnumerateObject().Select(p => p.Name).ShouldBe(["second"]);
        Directory.GetFiles(Path.GetDirectoryName(HeadsFile).ShouldNotBeNull()).Select(Path.GetFileName).ShouldBe(["pr-heads.json"]);
    }

    [Fact]
    public async Task AWriteThatFailsIsLoggedAndTheReadStillReturnsItsRow()
    {
        var repos = Clones(("SharpAstro", "pilot"));
        var github = new FakeGitHub();
        github.PutPullRequest(Recorded("ready") with { Repo = "SharpAstro/pilot", Head = "x" });
        // The data folder's place is a file: the folder cannot be made.
        var blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, "a file");
        var log = new StringWriter();
        var watch = Watch(repos, github, new TimerTime(Noon), log, PrHeadsFile.FileIn(blocker));

        var row = (await watch.RefreshAsync(Ct)).ShouldNotBeNull();

        row.PullRequests.Select(p => p.Head).ShouldBe(["x"]);
        log.ToString().ShouldContain("pull request watch: could not write pr-heads.json: ");
    }

    [Fact]
    public async Task AMergedPrTheNodeForgotIsWrittenAsMergedAtOnceAndNeverAsOpenWhenASearchStillListsItAsOpen()
    {
        var repos = Clones(("SharpAstro", "pilot"));
        var github = new FakeGitHub();
        var pr = Recorded("ready") with { Repo = "SharpAstro/pilot", Number = 41, Head = "merged-soon" };
        github.PutPullRequest(pr);
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var time = new TimerTime(Noon);
        var watch = Watch(repos, github, time, new StringWriter(), HeadsFile, state);
        await watch.RefreshAsync(Ct);
        File.ReadAllText(HeadsFile).ShouldContain("merged-soon");

        state.ForgetPullRequest("SharpAstro/pilot", 41);
        time.Advance(TimeSpan.FromMinutes(1));
        await watch.RefreshAsync(Ct);

        var entry = HeadOf("SharpAstro/pilot", "merged-soon");
        entry.GetProperty("state").GetString().ShouldBe("merged");
        entry.GetProperty("number").GetInt32().ShouldBe(41);
        entry.TryGetProperty("checks", out _).ShouldBeFalse();
        entry.GetProperty("closedAt").GetDateTimeOffset().ShouldNotBe(default);
    }

    private JsonElement HeadOf(string repo, string head)
    {
        var doc = JsonDocument.Parse(File.ReadAllBytes(HeadsFile));
        return doc.RootElement.GetProperty("repos").GetProperty(repo).GetProperty("heads").GetProperty(head).Clone();
    }

    private static ClosedPullRequest ClosedOne(int number, string head, DateTimeOffset at, string state = "merged") =>
        new("SharpAstro/pilot", number, $"https://github.com/SharpAstro/pilot/pull/{number}", head, state, at);

    private JsonElement Written(PullRequestRow[] open, ClosedPullRequest[] closed)
    {
        var row = new PullRequestsRow { ReadAt = Noon, PullRequests = open, Closed = closed, RepoReads = [new PullRequestRepoRead("SharpAstro/pilot", Noon, "DE1")] };
        new PrHeadsFile(HeadsFile) { Machine = "DE1" }.Save(row, Noon).ShouldBeNull();
        using var doc = JsonDocument.Parse(File.ReadAllBytes(HeadsFile));
        return doc.RootElement.GetProperty("repos").GetProperty("SharpAstro/pilot").GetProperty("heads").Clone();
    }

    [Fact]
    public void AnOpenPrAPrMergedTwoDaysAgoAndOneClosedTenDaysAgoWriteTheOpenAndTheMergedEntryOnly()
    {
        var open = Recorded("ready") with { Repo = "SharpAstro/pilot", Number = 50, Head = "open-one" };
        var heads = Written([open], [ClosedOne(51, "merged-one", Noon.AddDays(-2)), ClosedOne(52, "old-one", Noon.AddDays(-10), "closed")]);

        heads.EnumerateObject().Select(p => p.Name).ShouldBe(["merged-one", "open-one"]);
        heads.GetProperty("open-one").GetProperty("state").GetString().ShouldBe("open");
        var merged = heads.GetProperty("merged-one");
        (merged.GetProperty("state").GetString(), merged.GetProperty("number").GetInt32()).ShouldBe(("merged", 51));
        merged.GetProperty("closedAt").GetDateTimeOffset().ShouldBe(Noon.AddDays(-2));
    }

    [Fact]
    public void AnOpenAndAClosedPrFromOneHeadKeepTheOpenOne()
    {
        var open = Recorded("ready") with { Repo = "SharpAstro/pilot", Number = 60, Head = "same" };
        var heads = Written([open], [ClosedOne(61, "same", Noon.AddHours(-1), "closed")]);

        heads.GetProperty("same").GetProperty("number").GetInt32().ShouldBe(60);
        heads.GetProperty("same").GetProperty("state").GetString().ShouldBe("open");
    }

    [Fact]
    public void OfTwoClosedPrsFromOneHeadTheMostRecentlyClosedIsWritten()
    {
        var heads = Written([], [ClosedOne(70, "same", Noon.AddDays(-3)), ClosedOne(71, "same", Noon.AddDays(-1), "closed"), ClosedOne(72, "same", Noon.AddDays(-5))]);

        var entry = heads.GetProperty("same");
        (entry.GetProperty("number").GetInt32(), entry.GetProperty("state").GetString()).ShouldBe((71, "closed"));
    }

    [Fact]
    public void ADraftPrIsWrittenOpenWithDraftTrueAndAReadyOneWithDraftFalse()
    {
        var ready = Recorded("ready") with { Repo = "SharpAstro/pilot", Number = 80, Head = "ready-one", Draft = false };
        var heads = Written([ready, ready with { Number = 81, Head = "draft-one", Draft = true }], []);

        var draft = heads.GetProperty("draft-one");
        (draft.GetProperty("state").GetString(), draft.GetProperty("draft").GetBoolean()).ShouldBe(("open", true));
        heads.GetProperty("ready-one").GetProperty("draft").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public void TheVersionIsTwo() => PrHeadsFile.Version.ShouldBe(2);

    [Fact]
    public void TheReadmesExampleIsVersionTwoWithAMergedEntry()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Pilot.slnx")))
        {
            dir = dir.Parent;
        }
        dir.ShouldNotBeNull();
        var readme = File.ReadAllText(Path.Combine(dir.FullName, "src", "README.md"));
        var section = readme[readme.IndexOf("The PR heads file", StringComparison.Ordinal)..];
        var start = section.IndexOf("```json", StringComparison.Ordinal) + "```json".Length;
        var json = section[start..section.IndexOf("```", start, StringComparison.Ordinal)];
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("version").GetInt32().ShouldBe(2);
        doc.RootElement.GetProperty("repos").EnumerateObject()
            .SelectMany(r => r.Value.GetProperty("heads").EnumerateObject())
            .Any(h => h.Value.GetProperty("state").GetString() == "merged").ShouldBeTrue();
    }

    [Fact]
    public async Task AWatchWithNoHeadsFileWritesNothing()
    {
        var repos = Clones(("SharpAstro", "pilot"));
        var github = new FakeGitHub();
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var watch = new PullRequestWatch(state, new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [repos])), github, new TimerTime(Noon));

        await watch.RefreshAsync(Ct);

        Directory.Exists(Path.Combine(_root, "data")).ShouldBeFalse();
    }
}
