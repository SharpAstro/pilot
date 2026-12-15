using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// Set up on the Repos page (PIL543): who is offered it, the press running, each item's outcome, the node's refusal, a joined repo, an older node's
/// status, the terminal's cells, and a repeat frame over many repos that builds no row. In memory, CPU-rendered where it draws.
/// </summary>
public sealed class ReposSetupTests
{
    private static readonly DateTimeOffset At = Live.At;

    private static RepoStatus Repo(string name, bool? hasPilotMd, string? github = "example-org/widgets", bool unread = false) => new()
    {
        Name = name, Path = $"/home/ada/src/example-org/{name}", GitHub = github, Tracked = true, DefaultBranch = "main", Branch = "main",
        Ahead = 0, Behind = 0, UpdatedAt = At, HasPilotMd = hasPilotMd, Unread = unread,
    };

    private static ReposScreen Screen(params RepoStatus[] repos) => new(RepoLine.Build(repos, [], [], [], [], At), "live", At) { ReadAt = At };

    private static ReposView<RgbaImage> Page(RgbaImageRenderer renderer, Func<string, CancellationToken, Task<RepoSetupOutcome[]>>? setup)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Repos.Tracker = new BackgroundTaskTracker();
        chrome.Repos.SetupRepo = setup;
        return chrome.Repos;
    }

    private static System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<int>> Arrange(ReposView<RgbaImage> repos, ReposScreen screen, int columns = 200) =>
        Layout.Engine.Arrange(repos.Tree(screen), new Rect<int>(0, 0, columns, 80), CellMeasureContext.PixelAuthored);

    private static IEnumerable<string> Hits(ReposView<RgbaImage> repos, ReposScreen screen, int columns = 200) =>
        Arrange(repos, screen, columns).Select(a => a.Node.Hit).OfType<HitResult.ButtonHit>().Select(b => b.Action);

    private static void Click(ReposView<RgbaImage> repos, ReposScreen screen, string action, int columns = 200)
    {
        var arranged = Arrange(repos, screen, columns);
        var node = arranged.First(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == action);
        CellLayout.HitTest(arranged, node.Bounds.X, node.Bounds.Y);
    }

    private static string SetupHit(RepoStatus repo) => $"repo:{repo.Path}:setup";

    [Fact]
    public void ARepoOfThisNodeOnGitHubWithNoPilotMdIsOfferedSetUpAndNoOtherIs()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var repos = Page(renderer, (_, _) => Task.FromResult<RepoSetupOutcome[]>([]));
        var bare = Repo("bare", false);
        var screen = Screen(bare, Repo("marked", true), Repo("older", null), Repo("nogithub", false, github: null), Repo("unread", false, unread: true));

        var hits = Hits(repos, screen).Where(h => h.EndsWith(":setup", StringComparison.Ordinal)).ToList();

        hits.ShouldBe([SetupHit(bare)]);
        CellLayout.Describe(Arrange(repos, screen)).ShouldContain("Set up");
    }

    [Fact]
    public void APeersCloneAndAPageWithNoNodeToAskOfferNone()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var repos = Page(renderer, (_, _) => Task.FromResult<RepoSetupOutcome[]>([]));
        var peer = new NodeMark("10.0.0.2:47731", "10.0.0.2:47731", "DE1", false);
        var line = RepoLine.Build([Repo("bare", false)], [], [], [], [], At).Single().Marked(peer);
        var screen = new ReposScreen([line], "live", At) { ReadAt = At };

        Hits(repos, screen).ShouldNotContain(h => h.EndsWith(":setup", StringComparison.Ordinal));

        var none = Page(renderer, null);
        Hits(none, Screen(Repo("bare", false))).ShouldNotContain(h => h.EndsWith(":setup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APressShowsItRunningThenEachItemsOutcomeInWordsAndTheButtonGoesWhenTheNodeReadsTheRepoAgain()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var running = new TaskCompletionSource<RepoSetupOutcome[]>();
        string? asked = null;
        var repos = Page(renderer, (path, _) =>
        {
            asked = path;
            return running.Task;
        });
        var bare = Repo("bare", false);
        var screen = Screen(bare);
        var ended = Ended(repos);

        Click(repos, screen, SetupHit(bare));
        asked.ShouldBe(bare.Path);
        repos.SettingUp.ShouldBeTrue();
        var text = CellLayout.Describe(Arrange(repos, screen));
        text.ShouldContain("Setting up…");
        text.ShouldContain("setting up example-org/widgets…");
        // A second press while it runs is not there to make: the button has no hit.
        Hits(repos, screen).ShouldNotContain(SetupHit(bare));

        running.SetResult([
            new RepoSetupOutcome { Item = "PILOT.md", Status = RepoSetupStatus.Made, Detail = "wrote a starter, not committed" },
            new RepoSetupOutcome { Item = "label pilot: hold", Status = RepoSetupStatus.Present, Detail = "the repo has it" },
            new RepoSetupOutcome { Item = "Priority field", Status = RepoSetupStatus.Failed, Detail = "gh refused" },
            new RepoSetupOutcome { Item = "check hooks", Status = RepoSetupStatus.Skipped, Detail = "left alone" },
        ]);
        await ended;
        text = CellLayout.Describe(Arrange(repos, screen));
        text.ShouldContain("set up example-org/widgets: 1 failed, 1 made, 1 present, 1 skipped");
        text.ShouldContain("PILOT.md  made  wrote a starter, not committed");
        text.ShouldContain("label pilot: hold  present  the repo has it");
        text.ShouldContain("Priority field  failed  gh refused");
        text.ShouldContain("check hooks  skipped  left alone");

        // The node reads the repo again and finds the file: the button is gone, the outcomes stay until put away.
        var read = Screen(bare with { HasPilotMd = true });
        Hits(repos, read).ShouldNotContain(SetupHit(bare));
        CellLayout.Describe(Arrange(repos, read)).ShouldContain("PILOT.md  made");

        Click(repos, read, "repos:setup-clear");
        CellLayout.Describe(Arrange(repos, read)).ShouldNotContain("set up example-org/widgets");
    }

    [Fact]
    public async Task ARefusalIsSaidInTheNodesWordsWithItsOwnWayToPutItAway()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var repos = Page(renderer, (_, _) => Task.FromException<RepoSetupOutcome[]>(new InvalidOperationException("setup-repo is for this machine only")));
        var bare = Repo("bare", false);
        var screen = Screen(bare);

        await repos.SetupAsync(screen.Lines[0]);

        repos.SetupError.ShouldBe("setup-repo is for this machine only");
        CellLayout.Describe(Arrange(repos, screen)).ShouldContain("set up example-org/widgets refused: setup-repo is for this machine only");
        Click(repos, screen, "repos:setup-clear");
        repos.SetupError.ShouldBeNull();
        CellLayout.Describe(Arrange(repos, screen)).ShouldNotContain("set up example-org/widgets refused");
    }

    [Fact]
    public async Task AJoinedRepoActsOnThisNodesCloneAndOffersNoneWhenItsCloneHasThePilotMd()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var paths = new List<string>();
        var repos = Page(renderer, (path, _) =>
        {
            paths.Add(path);
            return Task.FromResult<RepoSetupOutcome[]>([]);
        });
        var here = new NodeMark("node.sock", "node.sock", "SE1", true);
        var peer = new NodeMark("10.0.0.2:47731", "10.0.0.2:47731", "DE1", false);
        RepoStatus Clone(string root, bool md) => Repo("widgets", md) with { Path = $"{root}/widgets" };
        ReposScreen Fleet(bool hereHasIt)
        {
            var lines = RepoLine.Fleet([
                ((NodeMark?)here, RepoLine.Build([Clone("/home/ada", hereHasIt)], [], [], [], [], At)),
                ((NodeMark?)peer, RepoLine.Build([Clone("/c", false)], [], [], [], [], At))]);
            return new ReposScreen(lines, "live", At) { ReadAt = At };
        }

        var screen = Fleet(false);
        var ended = Ended(repos);
        screen.Lines.ShouldHaveSingleItem().Joined.ShouldBeTrue();
        Click(repos, screen, "repo:/home/ada/widgets:setup");
        await ended;
        paths.ShouldBe(["/home/ada/widgets"]);

        // The peer's clone lacks it too, but it is not this node's to set up.
        Hits(repos, Fleet(true)).ShouldNotContain(h => h.EndsWith(":setup", StringComparison.Ordinal));
    }

    [Fact]
    public void TheTerminalDrawsTheSameButtonAndItsOutcomesOverCells()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var repos = Page(renderer, (_, _) => Task.FromResult<RepoSetupOutcome[]>([]));
        var bare = Repo("bare", false);
        var screen = Screen(bare);

        Hits(repos, screen, columns: 100).ShouldContain(SetupHit(bare));
        CellLayout.Describe(Arrange(repos, screen, columns: 100)).ShouldContain("Set up");
    }

    [Fact]
    public void TheEmptyPageNamesSetUpBesideAllRepos()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var repos = Page(renderer, null);
        repos.EmptyText(Screen()).ShouldContain("All repos");
        repos.EmptyText(Screen()).ShouldContain("Set up");
    }

    [Fact]
    public async Task ARepeatFrameOverManyReposBuildsNoRowAndAPressRebuildsOnlyItsOwn()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var running = new TaskCompletionSource<RepoSetupOutcome[]>();
        var repos = Page(renderer, (_, _) => running.Task);
        var many = Enumerable.Range(1, 60).Select(i => Repo($"a-repository-with-a-rather-long-name-number-{i}", false, github: $"example-org/a-repository-with-a-rather-long-name-number-{i}")).ToArray();
        var screen = Screen(many);

        repos.Tree(screen);
        var first = repos.RowBuilds;
        first.ShouldBeGreaterThanOrEqualTo(60);
        repos.Tree(screen);
        repos.RowBuilds.ShouldBe(first, "an unchanged frame builds no row");

        // One press changes what one row reads (Setting up…), and only that row is built again.
        var start = repos.SetupAsync(screen.Lines[0]);
        repos.Tree(screen);
        (repos.RowBuilds - first).ShouldBe(1);
        repos.Tree(screen);
        (repos.RowBuilds - first).ShouldBe(1);

        running.SetResult([]);
        await start;
    }

    // Completes when a press has ended: the page asks for a redraw after it stops being pending, so the gate is the press itself, never the clock.
    private static Task Ended(ReposView<RgbaImage> repos)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repos.Changed = () =>
        {
            if (!repos.SettingUp)
            {
                done.TrySetResult();
            }
        };
        return done.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
