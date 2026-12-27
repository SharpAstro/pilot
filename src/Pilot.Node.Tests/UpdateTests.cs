using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Updates;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Releases: GitHub's answer read, a zip checked and unpacked, an install swapped in place and put back when it
/// cannot be, and the node's policy over them.</summary>
public sealed class UpdateTests : IDisposable
{
    private const string Page = "https://github.com/SharpAstro/pilot/releases/";
    private static readonly ReleaseLayout Layout = new("pilot", ["pilot-node.exe"]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2u-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _install;

    public UpdateTests() => _install = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            TestDirs.DeleteTree(_root);
        }
    }

    [Fact]
    public void GitHubsLatestReleaseIsReadWithItsAssetsAndTheirDigests()
    {
        var json = $$"""
            {"tag_name":"v2.0.12","html_url":"{{Page}}tag/v2.0.12","assets":[
              {"name":"pilot-2.0.12-win-arm64.zip","browser_download_url":"{{Page}}download/v2.0.12/pilot-2.0.12-win-arm64.zip","digest":"sha256:ABCDEF","url":"https://api.github.com/repos/SharpAstro/pilot/releases/assets/42"},
              {"name":"foreign-api.zip","browser_download_url":"{{Page}}download/v2.0.12/foreign-api.zip","url":"https://example.com/repos/SharpAstro/pilot/releases/assets/7"},
              {"name":"elsewhere.zip","browser_download_url":"https://example.com/elsewhere.zip"}]}
            """;

        var release = GhReleaseFeed.ParseLatest(json, Page).ShouldNotBeNull();

        (release.Version, release.Tag).ShouldBe(("2.0.12", "v2.0.12"));
        release.Assets.Count.ShouldBe(2);
        release.Assets[0].ShouldBe(new ReleaseAsset("pilot-2.0.12-win-arm64.zip", $"{Page}download/v2.0.12/pilot-2.0.12-win-arm64.zip", "abcdef")
        {
            ApiUrl = "https://api.github.com/repos/SharpAstro/pilot/releases/assets/42",
        });
        // An API url that is not under this repo's assets is left null.
        release.Assets[1].ApiUrl.ShouldBeNull();
        GhReleaseFeed.ParseLatest(json.Replace(Page, "https://github.com/someone/else/releases/"), Page).ShouldBeNull();
        GhReleaseFeed.ParseLatest("""{"message":"Not Found"}""", Page).ShouldBeNull();
    }

    [Theory]
    [InlineData("2.0.0+82c872a", "2.0.12", true)]
    [InlineData("2.0.12", "v2.0.12", false)]
    [InlineData("2.0.12", "2.0.9", false)]
    [InlineData("2.0.12", "2.1.0-rc1", true)]
    [InlineData("2.0.12", "nonsense", false)]
    // The beta channel's: a release is newer than its own betas, a later beta than an earlier, by number not by text.
    [InlineData("2.0.4-beta.9", "2.0.4", true)]
    [InlineData("2.0.4", "2.0.4-beta.9", false)]
    [InlineData("2.0.4-beta.9", "2.0.4-beta.10", true)]
    [InlineData("2.0.4-beta.10+abc", "2.0.4-beta.9", false)]
    [InlineData("2.0.3", "2.0.4-beta.1", true)]
    [InlineData("2.0.4-beta.57", "2.0.3", false)]
    // pilot #1814: the beta of a release's own commit is numbered below it, so a beta node takes the release.
    [InlineData("2.2.0-beta.4100", "2.2.0", true)]
    [InlineData("2.2.0", "2.2.0-beta.4100", false)]
    public void ANewerReleaseIsOneWithHigherNumbers(string current, string latest, bool newer)
        => ReleaseVersions.IsNewer(current, latest).ShouldBe(newer);

    [Fact]
    public void TheBetaChannelPicksTheReleaseOverTheBetaOfItsOwnCommit()
    {
        // pilot #1814
        var release = new Release("2.2.0", "v2.2.0", Page + "tag/v2.2.0");
        GhReleaseFeed.Newer(release, new Release("2.2.0-beta.4100", "beta", Page + "tag/beta")).ShouldBe(release);
        var later = new Release("2.2.1-beta.4200", "beta", Page + "tag/beta");
        GhReleaseFeed.Newer(release, later).ShouldBe(later);
    }

    [Fact]
    public void TheBetaPrereleaseIsReadByItsTitle()
    {
        var json = $$"""
            {"tag_name":"beta","name":"v2.0.4-beta.57","prerelease":true,"html_url":"{{Page}}tag/beta",
             "assets":[{"name":"pilot-2.0.4-beta.57-win-x64.zip","browser_download_url":"{{Page}}download/beta/pilot-2.0.4-beta.57-win-x64.zip","digest":"sha256:ABC","url":"https://api.github.com/repos/SharpAstro/pilot/releases/assets/99"}]}
            """;

        var beta = GhReleaseFeed.ParseBeta(json, Page).ShouldNotBeNull();

        (beta.Version, beta.Tag).ShouldBe(("2.0.4-beta.57", "beta"));
        ReleaseInstall.AssetFor(beta, "win-x64", NodeUpdater.Layout).ShouldNotBeNull().ApiUrl.ShouldBe("https://api.github.com/repos/SharpAstro/pilot/releases/assets/99");
        GhReleaseFeed.ParseBeta(json.Replace("\"tag_name\":\"beta\"", "\"tag_name\":\"v2.0.4\""), Page).ShouldBeNull();
    }

    [Fact]
    public void ADownloadGoesOverRestAndSpendsNoGraphQlPoints()
    {
        var asset = new ReleaseAsset("pilot.zip", Page + "download/v1/pilot.zip", "abc") { ApiUrl = "https://api.github.com/repos/SharpAstro/pilot/releases/assets/42" };

        var args = GhReleaseFeed.DownloadArgs("SharpAstro/pilot", asset);

        args.ShouldBe(["api", "-H", "Accept: application/octet-stream", "repos/SharpAstro/pilot/releases/assets/42"]);
        args.ShouldNotContain("release");
        args.ShouldNotContain("download");
        args.ShouldNotContain("graphql");
        Pilot.Node.Flights.GhBudget.Spends(args).ShouldBeFalse();
        Should.Throw<IOException>(() => GhReleaseFeed.DownloadArgs("SharpAstro/pilot", asset with { ApiUrl = null })).Message.ShouldContain("no REST API address");
    }

    [Theory]
    [InlineData("GraphQL: API rate limit already exceeded for user ID 1", true)]
    [InlineData("API rate limit exceeded (HTTP 403)", true)]
    [InlineData("HTTP 404: Not Found", false)]
    public void ARateLimitedDownloadIsToldApartFromAFailedOne(string stderr, bool rateLimited)
    {
        var failure = GhReleaseFeed.DownloadFailure("pilot.zip", stderr);

        (failure is ReleaseRateLimitedException).ShouldBe(rateLimited);
        failure.Message.ShouldContain("pilot.zip");
    }

    [Fact]
    public async Task ARateLimitedDownloadStaysTheInstallFailuresCause()
    {
        var feed = Feed("2.0.2", new() { ["pilot-node.exe"] = "x" });
        var release = (await feed.LatestAsync(Ct)).ShouldNotBeNull();
        var limited = new ReleaseRateLimitedException("rate limit", null);

        var ex = await Should.ThrowAsync<ReleaseInstallException>(() => ReleaseInstall.StageAsync(new FailingFeed(release, limited), release, _install, "win-arm64", Layout, Ct));

        ex.InnerException.ShouldBeSameAs(limited);
    }

    [Fact]
    public void AMarkerListsFilesInsideTheFolderOnly()
    {
        var marker = ReleaseInstall.ParseMarker("2.0.12 win-arm64\npilot.exe\nFonts\\DejaVuSans.ttf\n../evil.dll\nC:/evil.dll\nVERSION\n").ShouldNotBeNull();

        (marker.Version, marker.Rid).ShouldBe(("2.0.12", "win-arm64"));
        marker.Files.ShouldBe(["pilot.exe", "Fonts/DejaVuSans.ttf", "VERSION"]);
        ReleaseInstall.ParseMarker("not-a-version win-arm64\n").ShouldBeNull();
    }

    [Fact]
    public async Task AReleaseIsStagedAndSwappedInAndTheOldReleasesExtraFilesGoAside()
    {
        Install("2.0.1", new() { ["pilot-node.exe"] = "old node", ["Fonts/a.ttf"] = "old font", ["gone.dll"] = "old dll" });
        var feed = Feed("2.0.2", new() { ["pilot-node.exe"] = "new node", ["Fonts/a.ttf"] = "new font", ["Fonts/b.ttf"] = "new font b" });
        var release = (await feed.LatestAsync(Ct)).ShouldNotBeNull();

        var (staging, staged) = await ReleaseInstall.StageAsync(feed, release, _install, "win-arm64", Layout, Ct);
        // A running binary is held open; it may be renamed, which is all the swap needs of it.
        using (var running = new FileStream(Path.Combine(_install, "pilot-node.exe"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            ReleaseInstall.Swap(staging, staged, _install, ReleaseInstall.ReadMarker(_install)).ShouldBeNull();
            Read("pilot-node.exe").ShouldBe("new node");
        }

        (Read("Fonts/a.ttf"), Read("Fonts/b.ttf")).ShouldBe(("new font", "new font b"));
        File.Exists(Path.Combine(_install, "gone.dll")).ShouldBeFalse();
        ReleaseInstall.Installed(_install, "2.0.2+abc").ShouldNotBeNull().Rid.ShouldBe("win-arm64");
        ReleaseInstall.CleanAside(_install).ShouldBe(0);
        Directory.EnumerateFiles(_root, "*" + ReleaseInstall.AsideSuffix + "*", SearchOption.AllDirectories).ShouldBeEmpty();
        Directory.Exists(staging).ShouldBeFalse();
    }

    [Fact]
    public async Task AZipThatIsNotTheOneGitHubListsIsNotStaged()
    {
        Install("2.0.1", new() { ["pilot-node.exe"] = "old node" });
        var feed = Feed("2.0.2", new() { ["pilot-node.exe"] = "new node" }, sha256: new string('0', 64));
        var release = (await feed.LatestAsync(Ct)).ShouldNotBeNull();

        var refused = await Should.ThrowAsync<ReleaseInstallException>(() => ReleaseInstall.StageAsync(feed, release, _install, "win-arm64", Layout, Ct));

        refused.Message.ShouldContain("SHA-256 differs");
        Read("pilot-node.exe").ShouldBe("old node");
    }

    [Fact]
    public async Task AFailureWithAnEmptyMessageStillSaysWhereAndWhat()
    {
        // 2.1.1-beta.2147 failed three times on LE1 with "not installed: " and nothing after it: an IOException whose
        // message was empty became the whole reason, on the card and in node.log.
        var zipFeed = Feed("2.0.2", new() { ["pilot-node.exe"] = "new node" });
        var release = (await zipFeed.LatestAsync(Ct)).ShouldNotBeNull();
        var feed = new FailingFeed(release, new IOException("") { HResult = unchecked((int)0x80070020) });

        var refused = await Should.ThrowAsync<ReleaseInstallException>(() => ReleaseInstall.StageAsync(feed, release, _install, "win-arm64", Layout, Ct));

        refused.Message.ShouldStartWith("downloading ");
        refused.Message.ShouldContain("IOException 0x80070020 with no message");
    }

    [Fact]
    public void AReasonIsNeverBlank()
    {
        ReleaseInstall.Why(new IOException("disk full")).ShouldBe("disk full");
        ReleaseInstall.Why(new IOException(" ", new UnauthorizedAccessException("denied"))).ShouldBe($"IOException 0x{new IOException().HResult:X8} with no message, from denied");
        new ReleaseInstallException("").Message.ShouldBe("no reason was given");
        new ReleaseInstallException("", new IOException("locked")).Message.ShouldBe("locked");
    }

    [Fact]
    public async Task AZipWithAPathOutsideItsFolderIsRefused()
    {
        var feed = Feed("2.0.2", new() { ["pilot-node.exe"] = "new node", ["../evil.dll"] = "evil" });
        var release = (await feed.LatestAsync(Ct)).ShouldNotBeNull();

        var refused = await Should.ThrowAsync<ReleaseInstallException>(() => ReleaseInstall.StageAsync(feed, release, _install, "win-arm64", Layout, Ct));

        refused.Message.ShouldContain("not a file inside it");
        File.Exists(Path.Combine(_root, "evil.dll")).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ASwapThatCannotFinishPutsBackWhatItReplaced()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "a file held without FileShare.Delete cannot be renamed on Windows only");
        Install("2.0.1", new() { ["pilot-node.exe"] = "old node", ["pilot.exe"] = "old cli" });
        var feed = Feed("2.0.2", new() { ["pilot-node.exe"] = "new node", ["pilot.exe"] = "new cli" });
        var release = (await feed.LatestAsync(Ct)).ShouldNotBeNull();
        var (staging, staged) = await ReleaseInstall.StageAsync(feed, release, _install, "win-arm64", Layout, Ct);

        string? failed;
        // The marker lists pilot-node.exe before pilot.exe (sorted), so the node goes in and the CLI is refused.
        using (new FileStream(Path.Combine(_install, "pilot.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            failed = ReleaseInstall.Swap(staging, staged, _install, ReleaseInstall.ReadMarker(_install));
        }

        failed.ShouldNotBeNull();
        (Read("pilot-node.exe"), Read("pilot.exe")).ShouldBe(("old node", "old cli"));
        ReleaseInstall.Installed(_install, "2.0.1").ShouldNotBeNull();
    }

    [Fact]
    public async Task AReplacedFileThatIsHeldGoesAsideUnderAFreshNameAndTheInstallGoesIn()
    {
        Install("2.0.1", new() { ["pilot-node.exe"] = "old node", ["pilot.exe"] = "old cli" });
        var feed = Feed("2.0.2", new() { ["pilot-node.exe"] = "new node", ["pilot.exe"] = "new cli" });
        var release = (await feed.LatestAsync(Ct)).ShouldNotBeNull();
        var (staging, staged) = await ReleaseInstall.StageAsync(feed, release, _install, "win-arm64", Layout, Ct);

        // Held the way a running binary is: open for reading, renamable.
        using (new FileStream(Path.Combine(_install, "pilot.exe"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            ReleaseInstall.Swap(staging, staged, _install, ReleaseInstall.ReadMarker(_install)).ShouldBeNull();

            (Read("pilot-node.exe"), Read("pilot.exe")).ShouldBe(("new node", "new cli"));
            Read("pilot.exe~old-1").ShouldBe("old cli");
        }

        ReleaseInstall.CleanAside(_install).ShouldBe(0);
        AsideFiles().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnEarlierAsideThatIsItselfHeldIsNeverReusedNorDeleted()
    {
        Install("2.0.1", new() { ["pilot-node.exe"] = "old node" });
        File.WriteAllText(Path.Combine(_install, "pilot-node.exe~old"), "first aside");
        File.WriteAllText(Path.Combine(_install, "pilot-node.exe~old2"), "second aside");
        File.WriteAllText(Path.Combine(_install, "pilot-node.exe~old-1"), "held aside");
        var feed = Feed("2.0.2", new() { ["pilot-node.exe"] = "new node" });
        var release = (await feed.LatestAsync(Ct)).ShouldNotBeNull();
        var (staging, staged) = await ReleaseInstall.StageAsync(feed, release, _install, "win-arm64", Layout, Ct);

        using (new FileStream(Path.Combine(_install, "pilot-node.exe~old-1"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            ReleaseInstall.Swap(staging, staged, _install, ReleaseInstall.ReadMarker(_install)).ShouldBeNull();

            Read("pilot-node.exe").ShouldBe("new node");
            Read("pilot-node.exe~old-2").ShouldBe("old node");
            (Read("pilot-node.exe~old"), Read("pilot-node.exe~old2"), Read("pilot-node.exe~old-1")).ShouldBe(("first aside", "second aside", "held aside"));
        }
    }

    [Fact]
    public void CleanAsideDeletesTheFreeAsidesOfEveryFormAndOnlyThose()
    {
        Install("2.0.2", new() { ["pilot-node.exe"] = "node" });
        string[] asides = ["pilot-node.exe~old", "pilot-node.exe~old2", "pilot-node.exe~old-1", "pilot-node.exe~old-12", "Fonts/a.ttf~old-3"];
        string[] kept = ["pilot-node.exe~older", "notes~old-x", "~old", "pilot-node.exe~old-"];
        foreach (var name in asides.Concat(kept))
        {
            var path = Path.Combine(_install, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path).ShouldNotBeNull());
            File.WriteAllText(path, name);
        }

        ReleaseInstall.CleanAside(_install).ShouldBe(0);

        asides.ShouldAllBe(a => !File.Exists(Path.Combine(_install, a)));
        kept.ShouldAllBe(k => File.Exists(Path.Combine(_install, k)));
    }

    // Before the node answers anybody: what an install pressed right after the start has staged is not taken for an earlier one's leftovers.
    [Fact]
    public async Task WhatEarlierInstallsLeftIsGoneOnceTheUpdaterHasStarted()
    {
        Install("2.0.1", Binaries("old"));
        var aside = Path.Combine(_install, "pilot-node.exe" + ReleaseInstall.AsideSuffix + "1");
        var staged = Path.Combine(_install, ReleaseInstall.StagingName, "pilot-node.exe");
        File.WriteAllText(aside, "older");
        Directory.CreateDirectory(Path.GetDirectoryName(staged).ShouldNotBeNull());
        File.WriteAllText(staged, "half an update");
        var updater = Updater(new NodeState(new InMemoryJournal(), TimeProvider.System), Feed("2.0.1", Binaries("old")), UpdatePolicy.Off, out _, out _);

        await updater.StartAsync(Ct);

        (File.Exists(aside), Directory.Exists(Path.GetDirectoryName(staged))).ShouldBe((false, false));
        await updater.StopAsync(Ct);
    }

    [Fact]
    public void CleanAsideLeavesTheHeldOnesAndCountsThem()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "a file held without FileShare.Delete cannot be deleted on Windows only");
        Install("2.0.2", new() { ["pilot-node.exe"] = "node" });
        string[] names = ["a.dll~old", "b.dll~old2", "c.dll~old-1", "d.dll~old-2"];
        foreach (var name in names)
        {
            File.WriteAllText(Path.Combine(_install, name), name);
        }

        using (new FileStream(Path.Combine(_install, "a.dll~old"), FileMode.Open, FileAccess.Read, FileShare.Read))
        using (new FileStream(Path.Combine(_install, "c.dll~old-1"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            ReleaseInstall.CleanAside(_install).ShouldBe(2);

            AsideFiles().Select(Path.GetFileName).Order().ShouldBe(["a.dll~old", "c.dll~old-1"]);
        }

        ReleaseInstall.CleanAside(_install).ShouldBe(0);
        AsideFiles().ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ASwapThatCannotMoveAsideAnOldOnlyFilePutsEverythingBackAndNamesTheHolder()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "a file held without FileShare.Delete cannot be renamed on Windows only");
        Install("2.0.1", new() { ["pilot-node.exe"] = "old node", ["Fonts/a.ttf"] = "old font", ["gone.dll"] = "old dll", ["Plugins/gone2.dll"] = "old dll 2" });
        var feed = Feed("2.0.2", new() { ["pilot-node.exe"] = "new node", ["Fonts/a.ttf"] = "new font", ["New/b.ttf"] = "new font b" });
        var release = (await feed.LatestAsync(Ct)).ShouldNotBeNull();
        var (staging, staged) = await ReleaseInstall.StageAsync(feed, release, _install, "win-arm64", Layout, Ct);
        var before = Snapshot();

        string? failed;
        // gone.dll goes aside, then gone2.dll is refused: the rest of the swap has been done by then, and all of it goes back.
        using (new FileStream(Path.Combine(_install, "Plugins", "gone2.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            failed = ReleaseInstall.Swap(staging, staged, _install, ReleaseInstall.ReadMarker(_install));
        }

        failed.ShouldNotBeNull().ShouldContain($"pid {Environment.ProcessId}");
        Snapshot().ShouldBe(before);
        ReleaseInstall.Installed(_install, "2.0.1").ShouldNotBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ASwapThatCannotReplaceAHeldFileNamesTheProcessHoldingIt()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "a file held without FileShare.Delete cannot be renamed on Windows only");
        Install("2.0.1", new() { ["pilot-node.exe"] = "old node", ["pilot.exe"] = "old cli" });
        var feed = Feed("2.0.2", new() { ["pilot-node.exe"] = "new node", ["pilot.exe"] = "new cli" });
        var release = (await feed.LatestAsync(Ct)).ShouldNotBeNull();
        var (staging, staged) = await ReleaseInstall.StageAsync(feed, release, _install, "win-arm64", Layout, Ct);
        var before = Snapshot();

        string? failed;
        using (new FileStream(Path.Combine(_install, "pilot.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            failed = ReleaseInstall.Swap(staging, staged, _install, ReleaseInstall.ReadMarker(_install));
        }

        failed.ShouldNotBeNull().ShouldContain("held by");
        failed.ShouldContain($"pid {Environment.ProcessId}");
        Snapshot().ShouldBe(before);
    }

    [Fact]
    public async Task AskRaisesACardWithUpdateOnce()
    {
        var node = NodeUpdater.Layout.Required[0];
        Install("2.0.1", Binaries("old"), rid: "test-rid");
        var feed = Feed("2.0.2", Binaries("new"), rid: "test-rid", layout: NodeUpdater.Layout);
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);

        var ask = Updater(state, feed, UpdatePolicy.Ask, out _, out _);
        await ask.CheckAsync(Ct);
        await ask.CheckAsync(Ct);

        var card = state.Cards(openOnly: true).ShouldHaveSingleItem();
        card.Kind.ShouldBe(NodeUpdater.Kind);
        card.Title.ShouldBe("pilot 2.0.2 is out (this is 2.0.1)");
        card.Choices.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            c => c.Label.ShouldBe("Install 2.0.2 and restart"), c => c.Verb.ShouldBe(Verbs.Update), c => c.Args.ShouldBe([UpdateArgs.Install]));

        Read(node).ShouldBe("old " + node);
    }

    [Fact]
    public async Task AnInstallWithAJobRunningAndOneQueuedSwapsInAtOnceAndSaysTheJobsCarryOn()
    {
        var node = NodeUpdater.Layout.Required[0];
        Install("2.0.1", Binaries("old"), rid: "test-rid");
        var feed = Feed("2.0.2", Binaries("new"), rid: "test-rid", layout: NodeUpdater.Layout);
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        PutJob(state, "j1", JobState.Running);
        PutJob(state, "j2", JobState.Queued);
        var updater = Updater(state, feed, UpdatePolicy.Off, out var successors, out var lifetime);

        var installed = await updater.RunAsync(Command(UpdateArgs.Install), Ct);

        installed.Ok.ShouldBeTrue(installed.Error);
        installed.Way.ShouldBe("2.0.1 -> 2.0.2; the node restarts; 2 jobs carry on");
        Read(node).ShouldBe("new " + node);
        successors.ShouldBe([Path.Combine(_install, node)]);
        lifetime.Stopped.ShouldBeTrue();
        state.Cards().ShouldHaveSingleItem().Title.ShouldBe("pilot 2.0.1 -> 2.0.2, installed by cli; the node restarts; 2 jobs carry on");
    }

    [Fact]
    public async Task UnderSystemdAnInstallStartsNoSuccessorAndStillSaysTheNodeRestartsAndTheJobsCarryOn()
    {
        var node = NodeUpdater.Layout.Required[0];
        Install("2.0.1", Binaries("old"), rid: "test-rid");
        var feed = Feed("2.0.2", Binaries("new"), rid: "test-rid", layout: NodeUpdater.Layout);
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        PutJob(state, "j1", JobState.Running);
        var updater = Updater(state, feed, UpdatePolicy.Off, out var successors, out var lifetime, systemd: true);

        var installed = await updater.RunAsync(Command(UpdateArgs.Install), Ct);

        installed.Ok.ShouldBeTrue(installed.Error);
        installed.Way.ShouldBe("2.0.1 -> 2.0.2; the node restarts; 1 job carries on");
        Read(node).ShouldBe("new " + node);
        successors.ShouldBeEmpty();
        lifetime.Stopped.ShouldBeTrue();
    }

    [Fact]
    public async Task AnAutoPolicyInstallsWithAJobRunning()
    {
        var node = NodeUpdater.Layout.Required[0];
        Install("2.0.1", Binaries("old"), rid: "test-rid");
        var feed = Feed("2.0.2", Binaries("new"), rid: "test-rid", layout: NodeUpdater.Layout);
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        PutJob(state, "j1", JobState.Running);
        var auto = Updater(state, feed, UpdatePolicy.Auto, out var successors, out var lifetime);

        await auto.CheckAsync(Ct);

        successors.ShouldBe([Path.Combine(_install, node)]);
        lifetime.Stopped.ShouldBeTrue();
        Read(node).ShouldBe("new " + node);
        state.Cards().ShouldHaveSingleItem().Title.ShouldBe("pilot 2.0.1 -> 2.0.2, installed by node; the node restarts; 1 job carries on");
    }

    private void PutJob(NodeState state, string id, JobState jobState) => state.PutJob(new JobRow
    {
        Id = id, Command = "dotnet test", Cwd = _root, State = jobState, LogPath = Path.Combine(_root, id + ".log"),
        Timeout = TimeSpan.FromHours(1), StartedAt = DateTimeOffset.UtcNow,
    });

    [Fact]
    public async Task AnInstallSwapsTheReleaseInStartsTheNewNodeAndStopsThisOne()
    {
        var node = NodeUpdater.Layout.Required[0];
        Install("2.0.1", Binaries("old"), rid: "test-rid");
        var feed = Feed("2.0.2", Binaries("new"), rid: "test-rid", layout: NodeUpdater.Layout);
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var updater = Updater(state, feed, UpdatePolicy.Off, out var successors, out var lifetime);

        var checkedOnly = await updater.RunAsync(Command(UpdateArgs.Check), Ct);
        checkedOnly.Way.ShouldBe("2.0.2 is out; this is 2.0.1");
        Read(node).ShouldBe("old " + node);

        var installed = await updater.RunAsync(Command(UpdateArgs.Install), Ct);

        installed.Ok.ShouldBeTrue(installed.Error);
        installed.Way.ShouldBe("2.0.1 -> 2.0.2; the node restarts");
        Read(node).ShouldBe("new " + node);
        successors.ShouldBe([Path.Combine(_install, node)]);
        lifetime.Stopped.ShouldBeTrue();
        state.Cards().ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            c => c.Bin.ShouldBe(CardBin.Handled), c => c.Title.ShouldBe("pilot 2.0.1 -> 2.0.2, installed by cli; the node restarts"));
    }

    [Fact]
    public async Task ABuildOfOnesOwnIsReplacedOnlyWhenAdopted()
    {
        var node = NodeUpdater.Layout.Required[0];
        File.WriteAllText(Path.Combine(_install, node), "my own build");
        var feed = Feed("2.0.2", Binaries("new"), rid: System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, layout: NodeUpdater.Layout);
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var updater = Updater(state, feed, UpdatePolicy.Auto, out _, out _, version: "2.0.0");

        var refused = await updater.RunAsync(Command(UpdateArgs.Install), Ct);
        refused.Error.ShouldNotBeNull().ShouldContain("--adopt");
        Read(node).ShouldBe("my own build");

        var adopted = await updater.RunAsync(Command(UpdateArgs.Install, UpdateArgs.Adopt), Ct);

        adopted.Ok.ShouldBeTrue(adopted.Error);
        Read(node).ShouldBe("new " + node);
        ReleaseInstall.ReadMarker(_install).ShouldNotBeNull().Version.ShouldBe("2.0.2");
    }

    [Fact]
    public async Task ARateLimitedInstallRaisesNoCardAndIsTriedAgainAfterTheReset()
    {
        var zipFeed = Feed("2.0.2", Binaries("new"), rid: System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, layout: NodeUpdater.Layout);
        var release = (await zipFeed.LatestAsync(Ct)).ShouldNotBeNull();
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
        var reset = clock.Now.AddMinutes(20);
        var feed = new SwitchFeed(release, zipFeed) { Failure = new ReleaseRateLimitedException("rate limit", reset) };
        var state = new NodeState(new InMemoryJournal(), clock);
        var updater = Updater(state, feed, UpdatePolicy.Auto, out var successors, out _, clock: clock);

        await updater.CheckAsync(Ct);

        feed.Downloads.ShouldBe(1);
        updater.RetryAt.ShouldBe(reset);
        updater.NextCheck(clock.Now.AddHours(6)).ShouldBe(reset);
        updater.NextCheck(clock.Now.AddMinutes(5)).ShouldBe(clock.Now.AddMinutes(5));
        state.Cards(openOnly: true).ShouldNotContain(c => c.Bin == CardBin.ForYou && c.Kind == NodeUpdater.Kind);

        clock.Now = reset.AddSeconds(1);
        feed.Failure = null;
        await updater.CheckAsync(Ct);

        feed.Downloads.ShouldBe(2);
        successors.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ARateLimitWithNoResetIsTriedAgainAfterTheUnknownResetOrTheHold()
    {
        Install("2.0.1", Binaries("old"), System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier);
        var zipFeed = Feed("2.0.2", Binaries("new"), rid: System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, layout: NodeUpdater.Layout);
        var release = (await zipFeed.LatestAsync(Ct)).ShouldNotBeNull();
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
        var feed = new SwitchFeed(release, zipFeed) { Failure = new ReleaseRateLimitedException("rate limit") };
        var state = new NodeState(new InMemoryJournal(), clock);
        var updater = Updater(state, feed, UpdatePolicy.Auto, out _, out _, clock: clock);

        var reason = await updater.RunAsync(Command(UpdateArgs.Install), Ct);

        // A manual install has nothing that retries: it records no retry time and tells the person when to install again, never "the node tries again".
        updater.RetryAt.ShouldBeNull();
        reason.Error.ShouldNotBeNull().ShouldContain("install again after");
        reason.Error.ShouldNotContain("tries again");
        await updater.CheckAsync(Ct);
        updater.RetryAt.ShouldBe(clock.Now + Pilot.Node.Flights.GhBudget.UnknownReset);
        state.Cards(openOnly: true).ShouldNotContain(c => c.Bin == CardBin.ForYou && c.Kind == NodeUpdater.Kind);

        var held = clock.Now.AddMinutes(11);
        var withHold = Updater(state, feed, UpdatePolicy.Auto, out _, out _, clock: clock, heldUntil: () => held);
        await withHold.CheckAsync(Ct);
        withHold.RetryAt.ShouldBe(held);
    }

    [Fact]
    public async Task APlainIOFailureStillRaisesTheCouldNotBeInstalledCard()
    {
        var zipFeed = Feed("2.0.2", Binaries("new"), rid: System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, layout: NodeUpdater.Layout);
        var release = (await zipFeed.LatestAsync(Ct)).ShouldNotBeNull();
        var feed = new SwitchFeed(release, zipFeed) { Failure = new IOException("disk full") };
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var updater = Updater(state, feed, UpdatePolicy.Auto, out _, out _);

        await updater.CheckAsync(Ct);
        await updater.CheckAsync(Ct);

        updater.RetryAt.ShouldBeNull();
        state.Cards(openOnly: true).Count(c => c.Bin == CardBin.ForYou && c.Title.Contains("could not be installed")).ShouldBe(1);
    }

    [Fact]
    public async Task TheCheckLoopComesBackAtTheResetNotAfterTheNormalInterval()
    {
        Install("2.0.1", Binaries("old"), System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier);
        var zipFeed = Feed("2.0.2", Binaries("new"), rid: System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, layout: NodeUpdater.Layout);
        var release = (await zipFeed.LatestAsync(Ct)).ShouldNotBeNull();
        var clock = new FiringClock(new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero));
        var start = clock.Now;
        var feed = new SwitchFeed(release, zipFeed);
        var state = new NodeState(new InMemoryJournal(), clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var updater = Updater(state, feed, UpdatePolicy.Auto, out _, out _, clock: clock, startSuccessor: _ =>
        {
            // The successor is the end of this node's loop, as it is of the real one.
            stop.Cancel();
            return true;
        });
        var reset = TimeSpan.FromMinutes(20);
        // The first check (after FirstCheckAfter) is refused with a reset 20 minutes on; the second, at the reset, gets the zip.
        feed.Failure = new ReleaseRateLimitedException("rate limit", start + updater.FirstCheckAfter + reset);
        feed.OnDownload = n =>
        {
            if (n == 2)
            {
                feed.Failure = null;
            }
        };

        try
        {
            await updater.StartAsync(stop.Token);
            await updater.ExecuteTask.ShouldNotBeNull().WaitAsync(TimeSpan.FromSeconds(5), Ct);

            feed.Downloads.ShouldBe(2);
            clock.Delays.ShouldBe(new[] { updater.FirstCheckAfter, reset });
            (clock.Now - start).ShouldBeLessThan(updater.CheckEvery);
            state.Cards(openOnly: true).ShouldNotContain(c => c.Bin == CardBin.ForYou && c.Kind == NodeUpdater.Kind);
            ReleaseInstall.ReadMarker(_install).ShouldNotBeNull().Version.ShouldBe("2.0.2");
        }
        finally
        {
            // The loop ends with its owner on every path: a failed assertion or a timed-out wait must not leave it running
            // on a clock whose timers cost no wall clock.
            await stop.CancelAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await updater.StopAsync(deadline.Token);
        }
    }

    [Fact]
    public void ARestRefusalNamingNoResetTakesItFromTheCoreLimitRead()
    {
        var reset = new DateTimeOffset(2026, 11, 29, 11, 0, 0, TimeSpan.Zero);
        const string rest = "API rate limit exceeded for user ID 1. (HTTP 403)";

        var read = GhReleaseFeed.DownloadFailure("pilot.zip", rest, reset.ToUnixTimeSeconds() + "\n");
        var unread = GhReleaseFeed.DownloadFailure("pilot.zip", rest, null);
        var garbled = GhReleaseFeed.DownloadFailure("pilot.zip", rest, "null");
        var named = GhReleaseFeed.DownloadFailure("pilot.zip", "rate limit, resets 2026-11-29T12:30:00Z", reset.ToUnixTimeSeconds().ToString());

        read.ShouldBeOfType<ReleaseRateLimitedException>().ResetAt.ShouldBe(reset);
        unread.ShouldBeOfType<ReleaseRateLimitedException>().ResetAt.ShouldBeNull();
        garbled.ShouldBeOfType<ReleaseRateLimitedException>().ResetAt.ShouldBeNull();
        // A time the refusal names itself wins over the read.
        named.ShouldBeOfType<ReleaseRateLimitedException>().ResetAt.ShouldBe(new DateTimeOffset(2026, 11, 29, 12, 30, 0, TimeSpan.Zero));
        // A secondary refusal leaves core points, so the read answers nothing (jq's empty) and the short hold stands.
        var secondary = GhReleaseFeed.DownloadFailure("pilot.zip", "You have exceeded a secondary rate limit. (HTTP 403)", "");
        secondary.ShouldBeOfType<ReleaseRateLimitedException>().ResetAt.ShouldBeNull();
        Pilot.Node.Flights.GhBudget.Spends([.. GhReleaseFeed.CoreResetArgs]).ShouldBeFalse();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheCoreResetFilterAnswersOnlyWhileTheCorePointsAreSpent()
    {
        // Runs the jq found on PATH (a standalone jq; gh embeds gojq instead, which may differ at the edges) on the filter
        // CoreResetArgs hands to gh, so the secondary case (points left, so no answer) is proved by the filter's own
        // output, not by comparing its text. A real process: hence Slow.
        var filter = GhReleaseFeed.CoreResetArgs[GhReleaseFeed.CoreResetArgs.ToList().IndexOf("--jq") + 1];
        var jq = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator)
            .SelectMany(d => new[] { Path.Combine(d, "jq"), Path.Combine(d, "jq.exe") })
            .FirstOrDefault(File.Exists);
        Assert.SkipUnless(jq is not null, "jq is not installed on this machine");

        async Task<string> Run(string json)
        {
            var info = new System.Diagnostics.ProcessStartInfo(jq.ShouldNotBeNull()) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
            info.ArgumentList.Add("-r");
            info.ArgumentList.Add(filter);
            using var process = System.Diagnostics.Process.Start(info).ShouldNotBeNull();
            await process.StandardInput.WriteAsync(json);
            process.StandardInput.Close();
            var output = await process.StandardOutput.ReadToEndAsync(Ct);
            await ExitWait.ForAsync(process, "jq", Ct);
            return output.Trim();
        }

        (await Run("""{"resources":{"core":{"remaining":0,"reset":1764424800}}}""")).ShouldBe("1764424800");
        (await Run("""{"resources":{"core":{"remaining":4200,"reset":1764424800}}}""")).ShouldBeEmpty();
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // A clock whose timers fire at once and move it by their due time: a Task.Delay costs no wall clock and is recorded.
    // A loop on it has no real wait, so it refuses a timer past MaxTimers: a runaway loop ends in a failed test, not a spin.
    private sealed class FiringClock(DateTimeOffset start) : TimeProvider
    {
        private const int MaxTimers = 20;
        private readonly System.Collections.Concurrent.ConcurrentQueue<TimeSpan> _delays = new();
        private long _ticks = start.UtcTicks;
        private int _timers;

        public DateTimeOffset Now => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public TimeSpan[] Delays => [.. _delays];

        public override DateTimeOffset GetUtcNow() => Now;

        // Task.Delay(.., TimeProvider, ..) hands its due time to CreateTimer, so the timer fires from there.
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (Interlocked.Increment(ref _timers) > MaxTimers)
            {
                // Thrown out of the loop's Task.Delay, it faults the loop, so the test's wait fails at once with this.
                throw new InvalidOperationException($"FiringClock: more than {MaxTimers} timers; the loop under test runs away");
            }
            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        private sealed class Timer(FiringClock clock, TimerCallback callback, object? state) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    clock._delays.Enqueue(dueTime);
                    Interlocked.Add(ref clock._ticks, dueTime.Ticks);
                    ThreadPool.QueueUserWorkItem(_ => callback(state));
                }
                return true;
            }

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    // A feed that fails its download with Failure while one is set, and serves the zip after.
    private sealed class SwitchFeed(Release release, ZipFeed inner) : IReleaseFeed
    {
        public Exception? Failure { get; set; }

        public int Downloads { get; private set; }

        /// <summary>Told each download's number before it runs, so a test can change Failure for it.</summary>
        public Action<int>? OnDownload { get; set; }

        public Task<Release?> LatestAsync(CancellationToken cancellationToken) => Task.FromResult<Release?>(release);

        public Task DownloadAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken)
        {
            Downloads++;
            OnDownload?.Invoke(Downloads);
            return Failure is { } failure ? Task.FromException(failure) : inner.DownloadAsync(release, asset, file, cancellationToken);
        }

        public Task VerifyBuilderAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private NodeUpdater Updater(NodeState state, IReleaseFeed feed, UpdatePolicy policy, out List<string> successors, out FakeLifetime lifetime, string version = "2.0.1", bool systemd = false, TimeProvider? clock = null, Func<DateTimeOffset?>? heldUntil = null, Func<string, bool>? startSuccessor = null)
    {
        var started = new List<string>();
        successors = started;
        lifetime = new FakeLifetime();
        return new NodeUpdater(state, new NodeOptions(Path.Combine(_root, "node.sock"), _root, UpdatePolicy: policy), feed, clock ?? TimeProvider.System, lifetime,
            NullLogger<NodeUpdater>.Instance)
        {
            InstallFolder = _install,
            Version = version,
            RestartedBySystemd = _ => systemd,
            StartSuccessor = path =>
            {
                started.Add(path);
                return startSuccessor?.Invoke(path) ?? true;
            },
            Smoke = (_, _, _) => Task.FromResult<string?>(null),
            HeldUntil = heldUntil ?? (() => null),
        };
    }

    // pilot's four binaries, each saying which it is.
    private static Dictionary<string, string> Binaries(string which) => NodeUpdater.Layout.Required.ToDictionary(n => n, n => $"{which} {n}");

    private static CommandRequest Command(params string[] args) => new() { Verb = Verbs.Update, Target = Verbs.NodeTarget, Args = args, Who = "cli" };

    private string Read(string file) => File.ReadAllText(Path.Combine(_install, file));

    private string[] AsideFiles()
        => [.. Directory.EnumerateFiles(_root, "*" + ReleaseInstall.AsideSuffix + "*", SearchOption.AllDirectories)];

    // The install folder as it is: every folder and every file with its text, the staging folder left out.
    private string[] Snapshot()
        => [.. Directory.EnumerateFileSystemEntries(_install, "*", SearchOption.AllDirectories)
            .Select(e => Path.GetRelativePath(_install, e).Replace('\\', '/'))
            .Where(e => e != ReleaseInstall.StagingName && !e.StartsWith(ReleaseInstall.StagingName + "/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(e => File.Exists(Path.Combine(_install, e)) ? $"{e}={Read(e)}" : e + "/")];

    // An installed release: its files and the marker that lists them.
    private void Install(string version, Dictionary<string, string> files, string rid = "win-arm64")
    {
        foreach (var (name, text) in files)
        {
            var path = Path.Combine(_install, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path).ShouldNotBeNull());
            File.WriteAllText(path, text);
        }
        File.WriteAllText(Path.Combine(_install, ReleaseInstall.MarkerName), Marker(version, rid, files.Keys));
    }

    private static string Marker(string version, string rid, IEnumerable<string> files)
        => string.Join('\n', [$"{version} {rid}", .. files.Append(ReleaseInstall.MarkerName).Order(StringComparer.Ordinal)]) + "\n";

    // A feed whose latest release has the zip for rid, as the release workflow makes it.
    private ZipFeed Feed(string version, Dictionary<string, string> files, string rid = "win-arm64", string? sha256 = null, ReleaseLayout? layout = null)
    {
        var name = (layout ?? Layout).AssetName(version, rid);
        var zip = Path.Combine(_root, name);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (var (file, text) in files.Append(new(ReleaseInstall.MarkerName, Marker(version, rid, files.Keys.Where(f => !f.StartsWith("..", StringComparison.Ordinal))))))
            {
                using var entry = archive.CreateEntry(file).Open();
                entry.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        var release = new Release(version, "v" + version, $"{Page}tag/v{version}")
        {
            Assets = [new ReleaseAsset(name, $"{Page}download/v{version}/{name}", sha256 ?? ReleaseInstall.Sha256Of(zip))],
        };
        return new ZipFeed(release, zip);
    }

    private sealed class ZipFeed(Release release, string zip) : IReleaseFeed
    {
        public Task<Release?> LatestAsync(CancellationToken cancellationToken) => Task.FromResult<Release?>(release);

        public Task DownloadAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken)
        {
            File.Copy(zip, file, overwrite: true);
            return Task.CompletedTask;
        }

        public Task VerifyBuilderAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FailingFeed(Release release, Exception failure) : IReleaseFeed
    {
        public Task<Release?> LatestAsync(CancellationToken cancellationToken) => Task.FromResult<Release?>(release);

        public Task DownloadAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken) => Task.FromException(failure);

        public Task VerifyBuilderAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public bool Stopped { get; private set; }

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => Stopped = true;
    }
}
