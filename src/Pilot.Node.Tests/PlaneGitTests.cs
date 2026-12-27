using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// <c>pilot git</c> (pilot #265): from a folder in a flight's plane the node runs status, diff, log, commit, fetch, merge and sync in the
/// flight's worktree and on its branch only, through the in-memory git (no real process), and refuses from a folder in no plane, from a plane
/// not on its branch, and for push and rebase. Each case reads the main checkout's HEAD, status and branches before and after.
/// </summary>
public sealed class PlaneGitTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2g-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<(string Cwd, string Args)> _runs = [];
    // The runs of the node's own background readers (the repo watch) while recording: kept apart so the command's runs stay its own (#1950).
    // Only the test that drives a watch pass inside the recording reads them, to prove the apart-keeping: that is their one use.
    private readonly List<(string Cwd, string Args)> _backgroundRuns = [];
    private TestGit? _gitModel;
    private NodeHarness? _nodeHarness;
    private Plane? _planeMade;
    private TestGit _git => _gitModel ?? throw new InvalidOperationException("InitializeAsync makes the git model");
    private NodeHarness _node => _nodeHarness ?? throw new InvalidOperationException("InitializeAsync starts the node");
    private Plane _plane => _planeMade ?? throw new InvalidOperationException("InitializeAsync makes the plane");
    private bool _recording;
    private bool _detached;

    private string Repo => Path.Combine(_root, "tianwen");

    private string PlanePath => _plane.Worktree;

    private string Branch => _plane.Branch;

    public async ValueTask InitializeAsync()
    {
        _gitModel = new TestGit(_root, realGit: false, () => { });
        _git.Intercept = (args, cwd) =>
        {
            if (_recording)
            {
                // Only the command's own flow (NodeCommands marks it foreground; the background readers clear the mark) is its run.
                var list = ProcessGate.InForeground ? _runs : _backgroundRuns;
                lock (list)
                {
                    list.Add((Path.GetFullPath(cwd), string.Join(' ', args)));
                }
            }
            // The model has no detached HEAD for a plane to be on: git prints HEAD for one, exit 0.
            return _detached && string.Join(' ', args) == "rev-parse --abbrev-ref HEAD" ? new GitRun(0, "HEAD\n", "") : null;
        };
        _planeMade = await new Planes(_git).MakeAsync(Repo, "TIA7", Ct);
        _nodeHarness = await NodeHarness.StartAsync(Ct, folder: _root, git: _git);
        _node.State.PutFlight(new FlightRow
        {
            Code = "TIA7", Repo = "tianwen", RepoPath = Repo, Issue = 7, Branch = _plane.Branch, Worktree = _plane.Worktree, Base = _plane.Base,
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow,
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_nodeHarness is { } harness)
        {
            await harness.DisposeAsync();
        }
        if (_gitModel is { } model)
        {
            model.Verify();
            model.Release();
        }
        TestDirs.DeleteTree(_root);
    }

    private string Git(string cwd, params string[] args) => TestGit.Answer(cwd, args) ?? throw new InvalidOperationException("the model does not own " + cwd);

    private async Task<(int Exit, string Output)> Pilot(string cwd, params string[] args)
    {
        var output = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, "git", .. args], cwd, output, output, Ct);
        return (exit, output.ToString());
    }

    /// <summary>
    /// Runs pilot git, recording the git runs of the command's own flow (ProcessGate.InForeground), not the node's own: a background
    /// reader such as the repo watch is kept apart in <c>_backgroundRuns</c>.
    /// </summary>
    private async Task<(int Exit, string Output, (string Cwd, string Args)[] Runs)> Recorded(string cwd, params string[] args) =>
        await RecordedAfter(null, cwd, args);

    /// <summary><see cref="Recorded"/> with <paramref name="beforeCommand"/> run inside the recording first, so its git runs are recorded too (as background runs where they are not the command's).</summary>
    private async Task<(int Exit, string Output, (string Cwd, string Args)[] Runs)> RecordedAfter(Func<Task>? beforeCommand, string cwd, params string[] args)
    {
        lock (_runs)
        {
            _runs.Clear();
        }
        lock (_backgroundRuns)
        {
            _backgroundRuns.Clear();
        }
        _recording = true;
        if (beforeCommand is not null)
        {
            await beforeCommand();
        }
        var (exit, output) = await Pilot(cwd, args);
        _recording = false;
        lock (_runs)
        {
            return (exit, output, [.. _runs]);
        }
    }

    // What the main checkout holds: its HEAD, its status, and its local branches other than the flight's own.
    private string Main() =>
        $"{Git(Repo, "rev-parse", "HEAD")}|{Git(Repo, "status", "--porcelain", "-uall")}|"
        + string.Join(',', Git(Repo, "for-each-ref", "--format=%(objectname) %(refname)", "refs/heads/").Split('\n').Where(l => !l.EndsWith(Branch, StringComparison.Ordinal)));

    private void InPlane(string relative, string text)
    {
        var path = Path.Combine(PlanePath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? PlanePath);
        File.WriteAllText(path, text);
    }

    private void CommitInPlane(string relative, string text, string message)
    {
        InPlane(relative, text);
        Git(PlanePath, "add", ".");
        Git(PlanePath, "commit", "-m", message);
    }

    // origin's main moves on, by a commit made in the main checkout and pushed.
    private void OriginMoves(string relative, string text, string message)
    {
        File.WriteAllText(Path.Combine(Repo, relative), text);
        Git(Repo, "add", ".");
        Git(Repo, "commit", "-m", message);
        Git(Repo, "push", "origin", "main");
        Git(Repo, "reset", "--hard", "HEAD~1");
    }

    private string DeepFolder()
    {
        var folder = Path.Combine(PlanePath, "src", "deep");
        Directory.CreateDirectory(folder);
        return folder;
    }

    [Theory]
    [InlineData("status")]
    [InlineData("diff")]
    [InlineData("log")]
    [InlineData("commit")]
    [InlineData("fetch")]
    [InlineData("merge")]
    [InlineData("sync")]
    [InlineData("push")]
    [InlineData("rebase")]
    public async Task FromTheMainCheckoutNothingRunsAndNoGitIsStarted(string step)
    {
        var before = Main();

        var (exit, output, runs) = await Recorded(Repo, step == "commit" ? [step, "msg"] : [step]);

        exit.ShouldBe(1, output);
        output.ShouldContain("in no flight's plane");
        runs.ShouldBeEmpty();
        Main().ShouldBe(before);
    }

    [Fact]
    public async Task StatusFromADeepFolderOfThePlaneRunsInThePlaneAndShowsItsBranchAndChanges()
    {
        InPlane("new.txt", "x\n");
        var before = Main();

        var (exit, output, runs) = await Recorded(DeepFolder(), "status");

        exit.ShouldBe(0, output);
        output.ShouldStartWith($"## {Branch}\n");
        output.ShouldContain("?? new.txt");
        runs.ShouldNotBeEmpty();
        runs.ShouldAllBe(r => r.Cwd == Path.GetFullPath(PlanePath));
        Main().ShouldBe(before);
    }

    [Fact]
    public async Task ACleanPlaneSaysSo()
    {
        var (exit, output) = await Pilot(PlanePath, "status");

        exit.ShouldBe(0, output);
        output.ShouldContain("working tree clean");
    }

    [Fact]
    public async Task DiffShowsThePlaneAgainstHeadAndStatNamesTheFilesAndAPathNarrowsIt()
    {
        CommitInPlane("a.txt", "one\n", "adds a");
        File.WriteAllText(Path.Combine(PlanePath, "README.md"), "hello\nmore\n");
        File.WriteAllText(Path.Combine(PlanePath, "a.txt"), "one\ntwo\n");
        var before = Main();

        var (exit, whole, runs) = await Recorded(DeepFolder(), "diff");
        var (_, stat) = await Pilot(PlanePath, "diff", "--stat");
        var (_, narrowed) = await Pilot(PlanePath, "diff", "a.txt");

        exit.ShouldBe(0, whole);
        whole.ShouldContain("README.md");
        whole.ShouldContain("a.txt");
        runs.ShouldAllBe(r => r.Cwd == Path.GetFullPath(PlanePath));
        stat.ShouldContain("README.md");
        stat.ShouldNotContain("+more");
        narrowed.ShouldContain("a.txt");
        narrowed.ShouldNotContain("README.md");
        Main().ShouldBe(before);
    }

    [Fact]
    public async Task DiffRefusesAPathOutsideThePlane()
    {
        var (exit, output, runs) = await Recorded(PlanePath, "diff", Path.Combine(_root, "elsewhere.txt"));

        exit.ShouldBe(1, output);
        output.ShouldContain("outside the plane");
        runs.ShouldNotContain(r => r.Args.StartsWith("diff", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LogListsThePlanesCommitsPastItsBaseAndANumberAsksForTheLastOnes()
    {
        CommitInPlane("a.txt", "1\n", "first of the plane");
        CommitInPlane("b.txt", "2\n", "second of the plane");
        var before = Main();

        var (exit, past, runs) = await Recorded(DeepFolder(), "log");
        var (_, one) = await Pilot(PlanePath, "log", "1");
        var (_, many) = await Pilot(PlanePath, "log", "5");

        exit.ShouldBe(0, past);
        past.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length.ShouldBe(2);
        past.ShouldContain("second of the plane");
        past.ShouldContain("first of the plane");
        past.ShouldNotContain("first\n");
        runs.ShouldAllBe(r => r.Cwd == Path.GetFullPath(PlanePath));
        one.Split('\n', StringSplitOptions.RemoveEmptyEntries).ShouldHaveSingleItem().ShouldContain("second of the plane");
        many.ShouldContain("first");
        Main().ShouldBe(before);
    }

    [Fact]
    public async Task ALogWithNothingPastTheBaseSaysSo()
    {
        var (exit, output) = await Pilot(PlanePath, "log");

        exit.ShouldBe(0, output);
        output.ShouldContain("no commits past origin/main");
    }

    [Fact]
    public async Task CommitStagesEveryChangeAndNamesTheNewCommit()
    {
        InPlane("src/a.txt", "a\n");
        InPlane("b.txt", "b\n");
        var before = Main();

        var (exit, output, runs) = await Recorded(DeepFolder(), "commit", "adds a and b");

        exit.ShouldBe(0, output);
        output.ShouldMatch(@"^committed [0-9a-f]+ adds a and b\n$");
        runs.ShouldAllBe(r => r.Cwd == Path.GetFullPath(PlanePath));
        Git(PlanePath, "status", "--porcelain", "-uall").ShouldBeEmpty();
        Git(PlanePath, "log", "--format=%s", "-1", "HEAD").ShouldBe("adds a and b");
        Main().ShouldBe(before);
    }

    [Fact]
    public async Task CommitStagesOnlyTheNamedPathsFromAFolderOfThePlane()
    {
        InPlane("src/deep/a.txt", "a\n");
        InPlane("b.txt", "b\n");

        var (exit, output) = await Pilot(DeepFolder(), "commit", "only a", "a.txt");

        exit.ShouldBe(0, output);
        output.ShouldContain("only a");
        Git(PlanePath, "status", "--porcelain", "-uall").ShouldBe("?? b.txt");
    }

    [Fact]
    public async Task CommitRefusesAPathOutsideThePlaneAndStagesNothing()
    {
        InPlane("b.txt", "b\n");

        var (exit, output) = await Pilot(PlanePath, "commit", "oops", "../tianwen/README.md");

        exit.ShouldBe(1, output);
        output.ShouldContain("outside the plane");
        Git(PlanePath, "status", "--porcelain", "-uall").ShouldBe("?? b.txt");
    }

    [Fact]
    public async Task NothingToCommitIsSaidAndIsNotAnError()
    {
        var (exit, output) = await Pilot(PlanePath, "commit", "nothing here");

        exit.ShouldBe(0, output);
        output.ShouldContain("nothing to commit");
        Git(PlanePath, "log", "--format=%s", "-1", "HEAD").ShouldBe("first");
    }

    [Fact]
    public async Task CommitWithNoMessageIsRefused()
    {
        var (exit, output) = await Pilot(PlanePath, "commit");

        exit.ShouldBe(1, output);
        output.ShouldContain("takes the message");
    }

    [Fact]
    public async Task FetchBringsOriginsBranchesInAndTouchesNoLocalBranch()
    {
        OriginMoves("from-origin.txt", "o\n", "origin moves");
        var before = Main();
        var tip = Git(PlanePath, "rev-parse", "origin/main");

        var (exit, output, runs) = await Recorded(DeepFolder(), "fetch");

        exit.ShouldBe(0, output);
        output.ShouldContain("fetched origin");
        runs.Select(r => r.Args).ShouldContain("fetch origin");
        runs.ShouldAllBe(r => r.Cwd == Path.GetFullPath(PlanePath));
        Git(PlanePath, "rev-parse", "origin/main").ShouldBe(tip);
        Main().ShouldBe(before);
    }

    // #1950: the repo watch's pass ran worktree list, status and more in the main checkout while a test recorded; none of that is the command's.
    [Fact]
    public async Task ARepoWatchPassInsideTheRecordingRunsGitInTheMainCheckoutAndIsNotTheCommandsRun()
    {
        OriginMoves("from-origin.txt", "o\n", "origin moves");
        var watch = _node.App.Services.GetRequiredService<RepoWatch>();

        var (exit, output, runs) = await RecordedAfter(() => watch.RefreshAsync(Ct, strict: true), DeepFolder(), "fetch");

        exit.ShouldBe(0, output);
        runs.ShouldAllBe(r => r.Cwd == Path.GetFullPath(PlanePath));
        BackgroundRuns().ShouldContain(r => r.Cwd == Path.GetFullPath(Repo));
        runs.Select(r => r.Args).ShouldContain("fetch origin");
    }

    private (string Cwd, string Args)[] BackgroundRuns()
    {
        lock (_backgroundRuns)
        {
            return [.. _backgroundRuns];
        }
    }

    [Fact]
    public async Task MergeFetchesThenBringsTheBaseInOnTheFlightsBranchOnly()
    {
        CommitInPlane("mine.txt", "m\n", "mine");
        OriginMoves("theirs.txt", "t\n", "theirs");
        var before = Main();

        var (exit, output, runs) = await Recorded(DeepFolder(), "merge");

        exit.ShouldBe(0, output);
        File.Exists(Path.Combine(PlanePath, "theirs.txt")).ShouldBeTrue();
        File.Exists(Path.Combine(PlanePath, "mine.txt")).ShouldBeTrue();
        runs.ShouldAllBe(r => r.Cwd == Path.GetFullPath(PlanePath));
        runs.Select(r => r.Args).ShouldContain("fetch origin");
        runs.Select(r => r.Args).ShouldContain(a => a.StartsWith("merge --no-edit -m Merge remote-tracking branch 'origin/main' into flight/") && a.EndsWith(" origin/main"));
        runs.Select(r => r.Args).ShouldNotContain("submodule update --init --recursive");
        Main().ShouldBe(before);
    }

    [Fact]
    public async Task AMergeInARepoWithSubmodulesUpdatesThemAfterwards()
    {
        CommitInPlane(".gitmodules", "[submodule \"x\"]\n\tpath = x\n\turl = ../x\n", "plane has a submodule");
        OriginMoves("theirs.txt", "t\n", "theirs");

        var (exit, output, runs) = await Recorded(DeepFolder(), "merge");

        exit.ShouldBe(0, output);
        output.ShouldContain("submodules updated to the merged pins");
        var args = runs.Select(r => r.Args).ToList();
        args.ShouldContain("submodule update --init --recursive");
        args.IndexOf("submodule update --init --recursive").ShouldBeGreaterThan(args.FindIndex(a => a.StartsWith("merge --no-edit ")));
    }

    [Fact]
    public async Task AFailedMergeInARepoWithSubmodulesUpdatesNone()
    {
        CommitInPlane(".gitmodules", "[submodule \"x\"]\n\tpath = x\n\turl = ../x\n", "plane has a submodule");
        CommitInPlane("shared.txt", "plane\n", "plane writes shared");
        OriginMoves("shared.txt", "origin\n", "origin writes shared");

        var (failed, _, failedRuns) = await Recorded(PlanePath, "merge");
        failed.ShouldBe(1);
        failedRuns.Select(r => r.Args).ShouldNotContain("submodule update --init --recursive");
    }

    [Fact]
    public async Task AMergeWhoseEveryFileWasResolvedToOursStillCommitsToConcludeIt()
    {
        CommitInPlane("shared.txt", "plane\n", "plane writes shared");
        OriginMoves("shared.txt", "origin\n", "origin writes shared");
        (await Pilot(PlanePath, "merge")).Exit.ShouldBe(1);

        InPlane("shared.txt", "plane\n");
        var (exit, output) = await Pilot(PlanePath, "commit", "merge origin/main, keeping ours");

        exit.ShouldBe(0, output);
        output.ShouldNotContain("nothing to commit");
        output.ShouldContain("committed");
        Git(PlanePath, "log", "--format=%s", "-1", "HEAD").ShouldBe("merge origin/main, keeping ours");
        Git(PlanePath, "status", "--porcelain", "-uall").ShouldBeEmpty();
    }

    [Fact]
    public async Task TheHabitualMessageOptionIsTakenAndAnyOtherOptionIsRefusedNotStagedAsAPath()
    {
        InPlane("a.txt", "a\n");

        var (exit, output) = await Pilot(PlanePath, "commit", "-m", "adds a");

        exit.ShouldBe(0, output);
        Git(PlanePath, "log", "--format=%s", "-1", "HEAD").ShouldBe("adds a");

        InPlane("b.txt", "b\n");
        var (refused, why) = await Pilot(PlanePath, "commit", "--amend");
        refused.ShouldBe(1);
        why.ShouldContain("the message is the first word");
        Git(PlanePath, "status", "--porcelain", "-uall").ShouldContain("?? b.txt");
    }

    [Fact]
    public async Task AMergeConflictIsLeftInPlaceNamesTheConflictedPathsAndACommitFinishesIt()
    {
        CommitInPlane("shared.txt", "plane\n", "plane writes shared");
        OriginMoves("shared.txt", "origin\n", "origin writes shared");
        var before = Main();

        var (exit, output) = await Pilot(PlanePath, "merge");

        exit.ShouldBe(1, output);
        output.ShouldContain("shared.txt");
        output.ShouldContain("pilot git commit");
        var (_, status) = await Pilot(PlanePath, "status");
        status.ShouldContain("UU shared.txt");
        var (stuck, why) = await Pilot(PlanePath, "commit", "merged");
        stuck.ShouldBe(1, why);
        why.ShouldContain("shared.txt");

        InPlane("shared.txt", "both\n");
        var (done, committed) = await Pilot(PlanePath, "commit", "merge origin/main");
        done.ShouldBe(0, committed);
        committed.ShouldContain("merge origin/main");
        Git(PlanePath, "status", "--porcelain", "-uall").ShouldBeEmpty();
        Main().ShouldBe(before);
    }

    [Fact]
    public async Task SyncFastForwardsToTheFlightBranchOnOrigin()
    {
        CommitInPlane("pushed.txt", "p\n", "pushed by the other node");
        Git(PlanePath, "push", "origin", Branch);
        Git(PlanePath, "reset", "--hard", "HEAD~1");
        File.Exists(Path.Combine(PlanePath, "pushed.txt")).ShouldBeFalse();
        var before = Main();

        var (exit, output, runs) = await Recorded(DeepFolder(), "sync");

        exit.ShouldBe(0, output);
        File.Exists(Path.Combine(PlanePath, "pushed.txt")).ShouldBeTrue();
        runs.ShouldAllBe(r => r.Cwd == Path.GetFullPath(PlanePath));
        runs.ShouldNotContain(r => r.Args.Contains("reset", StringComparison.Ordinal));
        Main().ShouldBe(before);
    }

    [Fact]
    public async Task SyncIsRefusedWhileThePlaneHoldsAnUncommittedChange()
    {
        CommitInPlane("pushed.txt", "p\n", "pushed");
        Git(PlanePath, "push", "origin", Branch);
        Git(PlanePath, "reset", "--hard", "HEAD~1");
        InPlane("wip.txt", "w\n");

        var (exit, output) = await Pilot(PlanePath, "sync");

        exit.ShouldBe(1, output);
        output.ShouldContain("would lose work");
        output.ShouldContain("wip.txt");
        File.Exists(Path.Combine(PlanePath, "wip.txt")).ShouldBeTrue();
        File.Exists(Path.Combine(PlanePath, "pushed.txt")).ShouldBeFalse();
    }

    [Fact]
    public async Task SyncIsRefusedWhenThePlaneHoldsACommitOriginLacks()
    {
        CommitInPlane("pushed.txt", "p\n", "pushed");
        Git(PlanePath, "push", "origin", Branch);
        CommitInPlane("local.txt", "l\n", "only here");

        var (exit, output) = await Pilot(PlanePath, "sync");

        exit.ShouldBe(1, output);
        output.ShouldContain("would lose work");
        output.ShouldContain("only here");
        File.Exists(Path.Combine(PlanePath, "local.txt")).ShouldBeTrue();
    }

    [Fact]
    public async Task SyncWithNothingPushedSaysOriginHasNoBranch()
    {
        var (exit, output) = await Pilot(PlanePath, "sync");

        exit.ShouldBe(1, output);
        output.ShouldContain($"origin has no {Branch}");
    }

    [Fact]
    public async Task APlaneOnAnotherBranchIsRefusedSayingWhatItIsOnAndRunsNothingElse()
    {
        Git(PlanePath, "checkout", "-b", "scratch");

        var (exit, output, runs) = await Recorded(PlanePath, "commit", "wrong branch");

        exit.ShouldBe(1, output);
        output.ShouldContain("is on scratch, not on " + Branch);
        runs.Select(r => r.Args).ShouldBe(["rev-parse --abbrev-ref HEAD"]);
    }

    [Fact]
    public async Task ADetachedPlaneIsRefused()
    {
        _detached = true;

        var (exit, output) = await Pilot(PlanePath, "status");

        exit.ShouldBe(1, output);
        output.ShouldContain("detached HEAD");
    }

    [Fact]
    public async Task PushIsRefusedNamingTheNodesPush()
    {
        var (exit, output, runs) = await Recorded(PlanePath, "push");

        exit.ShouldBe(1, output);
        output.ShouldContain("node pushes");
        output.ShouldContain("leg finishes");
        runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task RebaseIsRefusedNamingPilotGitMerge()
    {
        var (exit, output, runs) = await Recorded(PlanePath, "rebase", "origin/main");

        exit.ShouldBe(1, output);
        output.ShouldContain("pilot git merge");
        runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnyOtherStepIsRefusedListingTheOnesThereAre()
    {
        var (exit, output) = await Pilot(PlanePath, "reset");

        exit.ShouldBe(1, output);
        output.ShouldContain("status, diff, log, commit, fetch, merge, sync");
    }

    [Fact]
    public void LongOutputIsCutAtALineWithAWordOnWhatWasCutAndHowToNarrowIt()
    {
        var text = string.Concat(Enumerable.Range(0, 20_000).Select(i => $"line {i} of the diff\n"));

        var capped = PlaneGit.Capped(text, "Name paths.");

        capped.Length.ShouldBeLessThan(PlaneGit.OutputCap + 300);
        capped.ShouldContain(" more lines (");
        capped.ShouldEndWith("Name paths.\n");
        capped.Split('\n').Where(l => l.StartsWith("line ", StringComparison.Ordinal)).ShouldAllBe(l => l.EndsWith("of the diff", StringComparison.Ordinal));
        PlaneGit.Capped("short\n", null).ShouldBe("short\n");
    }
}
