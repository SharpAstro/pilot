using System.Diagnostics;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The Repos page's Sync: fetch everywhere, fast-forward only where the main checkout can take it, and say what was left alone and why.</summary>
public sealed class RepoSyncTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2y-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        TestDirs.DeleteTree(_root);
    }

    private string Clone(string name)
    {
        var git = Directory.CreateDirectory(Path.Combine(_root, name, ".git")).FullName;
        File.WriteAllText(Path.Combine(git, "config"), $"[remote \"origin\"]\n\turl = https://github.com/SharpAstro/{name}.git\n");
        return Path.Combine(_root, name);
    }

    private static FlightRow Flight(string code, string repo, string repoPath) => new()
    {
        Code = code, Repo = repo, RepoPath = repoPath, Issue = 1, Branch = $"flight/{code.ToLowerInvariant()}",
        Worktree = Path.Combine(repoPath, ".claude", "worktrees", code.ToLowerInvariant()), Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    /// <summary>What git says, by repo folder and command; a command not scripted fails, as git outside a repo does. Every call is kept.</summary>
    private sealed class ScriptedGit : IGit
    {
        public Dictionary<(string Cwd, string Command), GitRun> Replies { get; } = [];

        public List<(string Cwd, string Command)> Calls { get; } = [];

        public void Say(string cwd, string command, string output, int exit = 0) => Replies[(Norm(cwd), command)] = new GitRun(exit, output, exit == 0 ? "" : output);

        private static string Norm(string cwd) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));

        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            var command = string.Join(' ', args);
            lock (Calls)
            {
                Calls.Add((Norm(cwd), command));
            }
            return Task.FromResult(Replies.TryGetValue((Norm(cwd), command), out var reply) ? reply : new GitRun(128, "", "fatal: not scripted"));
        }

        /// <summary>A repo whose git says it is on <paramref name="branch"/> with these counts; fetch and (if asked) the fast-forward work.</summary>
        public void Repo(string path, string branch = "main", bool dirty = false, int ahead = 0, int behind = 0, bool upstream = true, bool fetches = true, bool merges = true, bool untrackedOnly = false, string? mergeError = null)
        {
            Say(path, "fetch -p --all", fetches ? "" : "fatal: unable to access 'https://github.com/': Could not resolve host", fetches ? 0 : 128);
            Say(path, "worktree list --porcelain", $"worktree {path.Replace('\\', '/')}\nHEAD aaaa\nbranch refs/heads/{branch}\n");
            if (upstream)
            {
                Say(path, "symbolic-ref --short refs/remotes/origin/HEAD", "origin/main\n");
            }
            // RepoWatch reads the plain status (untracked files count, the Repos page shows them); RepoSync the tracked-only form.
            Say(path, "status --porcelain -- . :(exclude).claude/worktrees", dirty ? " M a.cs\n" : untrackedOnly ? "?? .claude/stray.patch\n" : "");
            Say(path, "status --porcelain --untracked-files=no -- . :(exclude).claude/worktrees", dirty ? " M a.cs\n" : "");
            Say(path, "rev-list --left-right --count origin/main...HEAD", $"{behind}\t{ahead}\n");
            Say(path, "merge --ff-only origin/main", merges ? "Fast-forward\n" : mergeError ?? "fatal: Not possible to fast-forward, aborting.", merges ? 0 : 128);
        }
    }

    private static (RepoSync Sync, RepoWatch Watch) Sync(IGit git, FakeGitHub github, NodeState state, string root, TimeSpan? timeout = null)
    {
        var watch = new RepoWatch(state, new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [root])), new Planes(git), github, TimeProvider.System) { IssuesOff = new(TimeProvider.System), Parallelism = 1 };
        return (new RepoSync(git, new Planes(git), watch) { Timeout = timeout ?? TimeSpan.FromMinutes(2) }, watch);
    }

    [Fact]
    public async Task EachRepoIsFetchedButOnlyACleanCheckoutOnItsDefaultBranchThatIsBehindIsFastForwarded()
    {
        var git = new ScriptedGit();
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var paths = new Dictionary<string, string>();
        foreach (var name in new[] { "updated", "current", "dirty", "offbranch", "diverged", "noupstream", "nofetch", "ffrefused" })
        {
            paths[name] = Clone(name);
            state.PutFlight(Flight($"F{paths.Count}", name, paths[name]));
        }
        git.Repo(paths["updated"], behind: 3);
        git.Repo(paths["current"], ahead: 2);
        git.Repo(paths["dirty"], dirty: true, behind: 1);
        git.Repo(paths["offbranch"], branch: "feature/x", behind: 1);
        git.Repo(paths["diverged"], ahead: 1, behind: 4);
        git.Repo(paths["noupstream"], upstream: false, behind: 1);
        git.Repo(paths["nofetch"], fetches: false, behind: 1);
        git.Repo(paths["ffrefused"], behind: 1, merges: false);
        var github = new FakeGitHub();
        var (sync, _) = Sync(git, github, state, _root);

        var outcomes = await sync.SyncAsync(Ct);

        outcomes.Length.ShouldBe(8);
        RepoSyncOutcome Of(string name) => outcomes.Single(o => o.Name == name);
        (Of("updated").Status, Of("updated").Detail).ShouldBe((RepoSyncStatus.Updated, "main took 3 commits from origin/main"));
        Of("current").Status.ShouldBe(RepoSyncStatus.Current);
        Of("current").Detail.ShouldContain("2 ahead");
        (Of("dirty").Status, Of("dirty").Detail).ShouldBe((RepoSyncStatus.Skipped, "the main checkout has uncommitted changes to tracked files"));
        (Of("offbranch").Status, Of("offbranch").Detail).ShouldBe((RepoSyncStatus.Skipped, "the main checkout is on feature/x, not main"));
        (Of("diverged").Status, Of("diverged").Detail).ShouldBe((RepoSyncStatus.Skipped, "main has diverged from origin/main (1 ahead, 4 behind)"));
        Of("noupstream").Status.ShouldBe(RepoSyncStatus.Skipped);
        Of("noupstream").Detail.ShouldContain("no upstream");
        Of("nofetch").Status.ShouldBe(RepoSyncStatus.Failed);
        Of("nofetch").Detail.ShouldStartWith("git fetch failed: fatal: unable to access");
        Of("ffrefused").Status.ShouldBe(RepoSyncStatus.Failed);
        Of("ffrefused").Detail.ShouldContain("git merge --ff-only origin/main failed");

        // Every repo was fetched; only the two that could take it were asked to merge, and always fast-forward only, never a pull.
        git.Calls.Count(c => c.Command == "fetch -p --all").ShouldBe(8);
        git.Calls.Where(c => c.Command.StartsWith("merge", StringComparison.Ordinal)).Select(c => (Path.GetFileName(c.Cwd), c.Command))
            .ShouldBe([("updated", "merge --ff-only origin/main"), ("ffrefused", "merge --ff-only origin/main")], ignoreOrder: true);
        git.Calls.ShouldNotContain(c => c.Command.StartsWith("pull", StringComparison.Ordinal));

        // The repo status was read again after it.
        github.OpenPrCalls.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task AnUntrackedFileDoesNotHoldACheckoutBackAndARefusedFastForwardKeepsGitsWholeReasonOnOneLine()
    {
        var git = new ScriptedGit();
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var stray = Clone("stray");
        var refused = Clone("refused");
        state.PutFlight(Flight("F1", "stray", stray));
        state.PutFlight(Flight("F2", "refused", refused));
        git.Repo(stray, behind: 2, untrackedOnly: true);
        git.Repo(refused, behind: 1, merges: false, untrackedOnly: true,
            mergeError: "error: The following untracked working tree files would be overwritten by merge:\n\t.claude/stray.patch\n\tdocs/x.md\nPlease move or remove them before you merge.\nAborting\n");
        var (sync, _) = Sync(git, new FakeGitHub(), state, _root);

        var outcomes = await sync.SyncAsync(Ct);

        var updated = outcomes.Single(o => o.Name == "stray");
        (updated.Status, updated.Detail).ShouldBe((RepoSyncStatus.Updated, "main took 2 commits from origin/main"));
        var failed = outcomes.Single(o => o.Name == "refused");
        failed.Status.ShouldBe(RepoSyncStatus.Failed);
        failed.Detail.ShouldBe("git merge --ff-only origin/main failed: error: The following untracked working tree files would be overwritten by merge: .claude/stray.patch docs/x.md Please move or remove them before you merge. Aborting");
        failed.Detail.ShouldNotContain('\n');
    }

    [Fact]
    public async Task AVeryLongWholeReasonIsCutWithAnEllipsis()
    {
        var git = new ScriptedGit();
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var refused = Clone("refused");
        state.PutFlight(Flight("F1", "refused", refused));
        git.Repo(refused, behind: 1, merges: false, untrackedOnly: true,
            mergeError: "error: untracked files would be overwritten:\n" + string.Concat(Enumerable.Range(0, 500).Select(i => $"\tdocs/file{i}.md\n")));
        var (sync, _) = Sync(git, new FakeGitHub(), state, _root);

        var detail = (await sync.SyncAsync(Ct)).Single().Detail;

        detail.ShouldEndWith("…");
        detail.Length.ShouldBeLessThan(1100);
        detail.ShouldContain("git merge --ff-only origin/main failed: error: untracked files");
    }

    [Fact]
    public async Task OnlyTrackedReposAreSyncedAndTheLineReadsBackAsItsOutcome()
    {
        var git = new ScriptedGit();
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var flown = Clone("flown");
        var idle = Clone("idle");
        state.PutFlight(Flight("F1", "flown", flown));
        git.Repo(flown, behind: 1);
        git.Repo(idle, behind: 1);
        var (sync, _) = Sync(git, new FakeGitHub(), state, _root);

        var outcomes = await sync.SyncAsync(Ct);

        var only = outcomes.ShouldHaveSingleItem();
        only.Name.ShouldBe("flown");
        git.Calls.ShouldNotContain(c => Path.GetFileName(c.Cwd) == "idle" && c.Command.StartsWith("fetch", StringComparison.Ordinal));
        RepoSyncOutcome.Parse(string.Join('\n', outcomes.Select(o => o.Line()))).ShouldBe([only]);
    }

    [Fact]
    public async Task ASyncWhoseRepoReadFailsStillAnswersItsOutcomes()
    {
        var git = new ScriptedGit();
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var path = Clone("updated");
        state.PutFlight(Flight("F1", "updated", path));
        git.Repo(path, behind: 3);
        var (sync, watch) = Sync(git, new FakeGitHub(), state, _root);
        var log = new StringWriter();
        sync.Error = log;
        await watch.RefreshAsync(Ct);
        // A repo path with a NUL character fails the whole pass: the catalog cannot make a full path of it.
        state.PutFlight(Flight("NUL1", "repo", Path.Combine(_root, "n\0ul", "repo")));

        var outcomes = await sync.SyncAsync(Ct);

        outcomes.ShouldHaveSingleItem().Status.ShouldBe(RepoSyncStatus.Updated);
        log.ToString().ShouldContain("could not be refreshed after the sync");
    }

    [Fact]
    public async Task ASyncNamedForOneTrackedRepoTakesOnlyThatOneAndLeavesTheOthersCheckoutUnmoved()
    {
        var git = new ScriptedGit();
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var first = Clone("first");
        var second = Clone("second");
        state.PutFlight(Flight("F1", "first", first));
        state.PutFlight(Flight("F2", "second", second));
        git.Repo(first, behind: 2);
        git.Repo(second, behind: 5);
        var github = new FakeGitHub();
        var (sync, _) = Sync(git, github, state, _root);

        var byName = await sync.SyncAsync("first", Ct);
        var byPath = await sync.SyncAsync(first, Ct);

        byName.ShouldHaveSingleItem().Name.ShouldBe("first");
        byName[0].Status.ShouldBe(RepoSyncStatus.Updated);
        byPath.ShouldHaveSingleItem().Name.ShouldBe("first");
        git.Calls.ShouldNotContain(c => Path.GetFileName(c.Cwd) == "second" && (c.Command.StartsWith("fetch", StringComparison.Ordinal) || c.Command.StartsWith("merge", StringComparison.Ordinal)));
        github.OpenPrCalls.ShouldBeGreaterThan(0); // the watch was read afterwards
    }

    [Fact]
    public async Task ASyncNamedForAnUnknownRepoIsRefusedListingTheTrackedOnesAndTouchesNothing()
    {
        var git = new ScriptedGit();
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var first = Clone("first");
        var second = Clone("second");
        state.PutFlight(Flight("F1", "first", first));
        state.PutFlight(Flight("F2", "second", second));
        git.Repo(first, behind: 1);
        git.Repo(second, behind: 1);
        var (sync, _) = Sync(git, new FakeGitHub(), state, _root);

        var refused = await Should.ThrowAsync<FlightException>(() => sync.SyncAsync("nope", Ct));

        refused.Message.ShouldContain("nope is not a tracked repo");
        refused.Message.ShouldContain("first");
        refused.Message.ShouldContain("second");
        git.Calls.ShouldNotContain(c => c.Command.StartsWith("fetch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASyncWithNoRepoStillTakesEveryTrackedOne()
    {
        var git = new ScriptedGit();
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var first = Clone("first");
        var second = Clone("second");
        state.PutFlight(Flight("F1", "first", first));
        state.PutFlight(Flight("F2", "second", second));
        git.Repo(first, behind: 1);
        git.Repo(second, behind: 1);
        var (sync, _) = Sync(git, new FakeGitHub(), state, _root);

        (await sync.SyncAsync(null, Ct)).Select(o => o.Name).ShouldBe(["first", "second"], ignoreOrder: true);
        (await sync.SyncAsync(Ct)).Length.ShouldBe(2);
    }

    [Fact]
    [Trait("Category", "Slow")] // Starts the node, whose repo watch reads git.
    public async Task ThePilotReposSyncCommandSendsTheRepoItIsGivenAndTheNodeRefusesAnUnknownOne()
    {
        var repo = Clone("tianwen");
        await using var node = await NodeHarness.StartAsync(Ct, watchtower: false);
        node.State.PutFlight(Flight("TIA1", "tianwen", repo));

        var output = new StringWriter();
        var error = new StringWriter();
        (await PilotCommand.RunAsync(["--node-socket", node.SocketPath, "repos", "sync", "nope"], _root, output, error, Ct)).ShouldNotBe(0);

        (output.ToString() + error.ToString()).ShouldContain("nope is not a tracked repo");
    }

    [Fact]
    public async Task AGitThatHangsIsCutOffWithItsOwnOutcomeAndTheOtherReposStillSync()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var slow = Clone("slow");
        var fast = Clone("fast");
        state.PutFlight(Flight("F1", "slow", slow));
        state.PutFlight(Flight("F2", "fast", fast));
        var git = new HangingGit(slow);
        git.Repo(fast, behind: 1);
        var (sync, _) = Sync(git, new FakeGitHub(), state, _root, timeout: TimeSpan.FromMilliseconds(200));

        var outcomes = await sync.SyncAsync(Ct);

        outcomes.Single(o => o.Name == "slow").Status.ShouldBe(RepoSyncStatus.Failed);
        outcomes.Single(o => o.Name == "slow").Detail.ShouldContain("ran past");
        outcomes.Single(o => o.Name == "fast").Status.ShouldBe(RepoSyncStatus.Updated);
    }

    /// <summary>A git that never answers a fetch in one folder.</summary>
    private sealed class HangingGit(string hangs) : IGit
    {
        private readonly ScriptedGit _inner = new();

        public void Repo(string path, int behind) => _inner.Repo(path, behind: behind);

        public async Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            if (args[0] == "fetch" && Path.GetFullPath(cwd) == Path.GetFullPath(hangs))
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return await _inner.RunAsync(args, cwd, cancellationToken);
        }
    }

    private static string Git(string cwd, params string[] args)
    {
        return HelperGit.Run(cwd, args);
    }

    [Fact]
    [Trait("Category", "Slow")] // About git itself: a clone one commit behind a real bare origin, which the sync fast-forwards with git's own merge.
    public async Task ThroughARealNodeSyncFastForwardsARealCloneIsJournaledAndRefusedFromTheWatchtowerAndTheLan()
    {
        // A clone one commit behind its bare origin, on main.
        var origin = Path.Combine(_root, "origin.git");
        var repo = Path.Combine(_root, "tianwen");
        var other = Path.Combine(_root, "elsewhere", "tianwen");
        Directory.CreateDirectory(repo);
        Git(_root, "init", "-q", "--bare", "-b", "main", origin);
        Git(repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo, "README.md"), "hello\n");
        Git(repo, "add", ".");
        Git(repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "first");
        Git(repo, "remote", "add", "origin", "https://github.com/SharpAstro/tianwen.git");
        Git(repo, "config", $"url.{origin.Replace('\\', '/')}.insteadOf", "https://github.com/SharpAstro/tianwen.git");
        Git(repo, "push", "-q", "-u", "origin", "main");
        Git(repo, "remote", "set-head", "origin", "main");
        Git(_root, "clone", "-q", origin, other);
        File.WriteAllText(Path.Combine(other, "more.txt"), "more\n");
        Git(other, "add", ".");
        Git(other, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "second");
        Git(other, "push", "-q", "origin", "main");

        var port = Port();
        await using var node = await NodeHarness.StartAsync(Ct, watchtower: false, lanPort: port);
        node.State.PutFlight(Flight("TIA1", "tianwen", repo));

        var watchtower = $"{node.Options.Machine.ToLowerInvariant()}-watchtower";
        var refused = await node.Client.SendAsync(new CommandRequest { Verb = Verbs.SyncRepos, Target = Verbs.NodeTarget, Who = watchtower }, Ct);
        refused.Response.ShouldNotBeNull().Error.ShouldNotBeNull().ShouldContain("watchtower");
        using (var machine = new PairedTestMachine())
        using (var remote = await machine.AsStrangerAsync(node))
        {
            (await remote.SendAsync(new CommandRequest { Verb = Verbs.SyncRepos, Target = Verbs.NodeTarget, Who = "se2-gui" }, Ct)).Error.ShouldNotBeNull().ShouldContain("needs a grant");
            (await remote.SendAsync(new CommandRequest { Verb = Verbs.CreateIssue, Target = Verbs.RepoTarget(repo), Args = ["x"], Who = "se2-gui" }, Ct)).Error.ShouldNotBeNull().ShouldContain("needs a grant");
        }
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.CreateIssue, Target = Verbs.RepoTarget(repo), Args = ["x"], Who = watchtower }, Ct))
            .Response.ShouldNotBeNull().Error.ShouldNotBeNull().ShouldContain("watchtower");

        var sent = await node.Client.SendAsync(new CommandRequest { Verb = Verbs.SyncRepos, Target = Verbs.NodeTarget, Who = "gui" }, Ct);

        sent.Response.ShouldNotBeNull().Ok.ShouldBeTrue(sent.Response.Error);
        var outcome = RepoSyncOutcome.Parse(sent.Response.Made).ShouldHaveSingleItem();
        (outcome.Name, outcome.Status).ShouldBe(("tianwen", RepoSyncStatus.Updated));
        File.Exists(Path.Combine(repo, "more.txt")).ShouldBeTrue();
        Git(repo, "rev-list", "--count", "HEAD").ShouldBe("2");

        // A second sync has nothing to take; and the CLI prints each repo's outcome.
        var output = new StringWriter();
        (await PilotCommand.RunAsync(["--node-socket", node.SocketPath, "repos", "sync"], _root, output, new StringWriter(), Ct)).ShouldBe(0);
        output.ToString().ShouldContain("tianwen  current  main is up to date");

        // The status the node serves was read after the sync, and the black box has both syncs, and nothing of the refused ones' doing.
        using var box = new StreamReader(new FileStream(Path.Combine(node.Options.DataFolder, "store", FileJournal.BlackBoxFile), FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        var syncs = box.ReadToEnd().Split('\n').Where(l => l.Contains("\"verb\":\"sync-repos\"", StringComparison.Ordinal) && l.Contains("\"ok\":true", StringComparison.Ordinal)).ToList();
        syncs.Count.ShouldBe(2);
        syncs.ShouldAllBe(l => l.Contains("\"who\":\"gui\"", StringComparison.Ordinal) || l.Contains("\"who\":\"cli\"", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Slow")] // About git itself: a clone one commit behind a real bare origin, which the sync fast-forwards with git's own merge.
    public async Task AMergeOnlySyncTakesWhatWasAlreadyFetchedWhereTheFullSyncFailsOnAnUnreachableRemote()
    {
        // A clone one commit behind a bare origin, whose new commit it has fetched; then the origin goes away.
        var origin = Path.Combine(_root, "origin.git");
        var repo = Path.Combine(_root, "tianwen");
        var other = Path.Combine(_root, "elsewhere", "tianwen");
        Git(_root, "init", "-q", "--bare", "-b", "main", origin);
        Git(_root, "clone", "-q", origin, repo);
        File.WriteAllText(Path.Combine(repo, "README.md"), "hello\n");
        Git(repo, "add", ".");
        Git(repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "first");
        Git(repo, "push", "-q", "-u", "origin", "main");
        Git(repo, "remote", "set-head", "origin", "main");
        Git(_root, "clone", "-q", origin, other);
        File.WriteAllText(Path.Combine(other, "more.txt"), "more\n");
        Git(other, "add", ".");
        Git(other, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "second");
        Git(other, "push", "-q", "origin", "main");
        Git(repo, "fetch", "-q", "--all");
        Git(repo, "remote", "set-url", "origin", Path.Combine(_root, "gone.git"));
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var (sync, _) = Sync(new GitCli(), new FakeGitHub(), state, _root);

        var full = await sync.SyncOneAsync("tianwen", repo, fetch: true, Ct);
        var mergeOnly = await sync.SyncOneAsync("tianwen", repo, fetch: false, Ct);

        full.Status.ShouldBe(RepoSyncStatus.Failed);
        full.Detail.ShouldStartWith("git fetch failed");
        (mergeOnly.Status, mergeOnly.Detail).ShouldBe((RepoSyncStatus.Updated, "main took 1 commit from origin/main"));
        File.Exists(Path.Combine(repo, "more.txt")).ShouldBeTrue();
        (await sync.SyncOneAsync("tianwen", repo, fetch: false, Ct)).Status.ShouldBe(RepoSyncStatus.Current);
    }

    /// <summary>A git that answers a fetch slowly and, once a fast-forward is done, says the clone is level with origin.</summary>
    private sealed class MovingGit(string path) : IGit
    {
        private readonly ScriptedGit _inner = new();

        public int Merges { get; private set; }

        public void Behind(int behind) => _inner.Repo(path, behind: behind);

        public async Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            if (args[0] == "fetch")
            {
                await Task.Delay(150, cancellationToken);
            }
            var run = await _inner.RunAsync(args, cwd, cancellationToken);
            if (args[0] == "merge" && run.Ok)
            {
                Merges++;
                _inner.Say(path, "rev-list --left-right --count origin/main...HEAD", "0\t0\n");
            }
            return run;
        }
    }

    [Fact]
    public async Task TwoSyncsOfTheSameCloneStartedTogetherTakeTurnsOneUpdatesAndTheOtherFindsItCurrent()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var repo = Clone("busy");
        var git = new MovingGit(repo);
        git.Behind(2);
        var (sync, _) = Sync(git, new FakeGitHub(), state, _root);

        var outcomes = await Task.WhenAll(sync.SyncOneAsync("busy", repo, Ct), sync.SyncOneAsync("busy", repo, Ct));

        outcomes.ShouldNotContain(o => o.Status == RepoSyncStatus.Failed);
        outcomes.Count(o => o.Status == RepoSyncStatus.Updated).ShouldBe(1);
        outcomes.Count(o => o.Status == RepoSyncStatus.Current).ShouldBe(1);
        git.Merges.ShouldBe(1);
    }

    private (RepoSync Sync, ScriptedGit Git, List<(string Cwd, string Command)> Queued) Seeded(string clone, bool on, int behind, string? solution, bool optIn = true)
    {
        var git = new ScriptedGit();
        git.Repo(clone, behind: behind);
        git.Say(clone, "rev-parse HEAD", "abc123\n");
        if (solution is not null)
        {
            var folder = Path.GetDirectoryName(Path.Combine(clone, solution)).ShouldNotBeNull();
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(clone, solution), "");
            if (optIn)
            {
                File.WriteAllText(Path.Combine(folder, "Directory.Packages.props"), "<Project><ItemGroup><PackageVersion Include=\"Microsoft.MSBuildCache.Local\" Version=\"0.1.0\" /></ItemGroup></Project>");
            }
        }
        var queued = new List<(string Cwd, string Command)>();
        var (sync, _) = Sync(git, new FakeGitHub(), new NodeState(new InMemoryJournal(), TimeProvider.System), _root);
        sync.Seed = new BuildSeed(git, () => on, (cwd, command) =>
        {
            queued.Add((cwd, command));
            return null;
        });
        return (sync, git, queued);
    }

    [Fact]
    public async Task ASyncThatMovesHeadQueuesOneSeedBuildOfTheCloneInTheChecksFormOncePerHead()
    {
        var clone = Clone("seeded");
        var (sync, _, queued) = Seeded(clone, on: true, behind: 2, solution: "src/Seeded.slnx");

        (await sync.SyncOneAsync("seeded", clone, Ct)).Status.ShouldBe(RepoSyncStatus.Updated);
        queued.ShouldBe([(Path.Combine(clone, "src"), "dotnet build Seeded.slnx -c Release")]);

        // The same HEAD again (the scripted clone stays behind and takes the merge once more): nothing more.
        (await sync.SyncOneAsync("seeded", clone, Ct)).Status.ShouldBe(RepoSyncStatus.Updated);
        queued.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ASeedIsQueuedOnlyWithTheSettingOnAndHeadMovedAndASolutionToBuild()
    {
        var off = Clone("off");
        var (offSync, _, offQueued) = Seeded(off, on: false, behind: 1, solution: "Off.slnx");
        await offSync.SyncOneAsync("off", off, Ct);
        offQueued.ShouldBeEmpty();

        var level = Clone("level");
        var (levelSync, _, levelQueued) = Seeded(level, on: true, behind: 0, solution: "Level.slnx");
        (await levelSync.SyncOneAsync("level", level, Ct)).Status.ShouldBe(RepoSyncStatus.Current);
        levelQueued.ShouldBeEmpty();

        var bare = Clone("bare");
        var (bareSync, _, bareQueued) = Seeded(bare, on: true, behind: 1, solution: null);
        (await bareSync.SyncOneAsync("bare", bare, Ct)).Status.ShouldBe(RepoSyncStatus.Updated);
        bareQueued.ShouldBeEmpty();

        var plain = Clone("plain");
        var (plainSync, _, plainQueued) = Seeded(plain, on: true, behind: 1, solution: "Plain.slnx", optIn: false);
        (await plainSync.SyncOneAsync("plain", plain, Ct)).Status.ShouldBe(RepoSyncStatus.Updated);
        plainQueued.ShouldBeEmpty();

        var root = Clone("rooted");
        var (rootSync, _, rootQueued) = Seeded(root, on: true, behind: 1, solution: "Rooted.sln");
        await rootSync.SyncOneAsync("rooted", root, Ct);
        rootQueued.ShouldBe([(root, "dotnet build Rooted.sln -c Release")]);
    }

    [Fact]
    public async Task CreateIssueAsksGhForTheTitleAndBodyAndReturnsItsNumberAndRefusesWithoutATitle()
    {
        await using var node = await NodeHarness.StartOnModelAsync(Ct);
        var repo = Path.Combine(node.Folder, "tianwen");
        Directory.CreateDirectory(repo);
        node.Repos.ShouldNotBeNull().Run(repo, "init", "-q", "-b", "main");

        var made = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.CreateIssue, Target = Verbs.RepoTarget(repo), Args = ["Planets", "on the GPU", "please"], Who = "gui" }, Ct)).Response.ShouldNotBeNull();

        made.Ok.ShouldBeTrue(made.Error);
        made.Made.ShouldBe("1");
        node.GitHub.IssuesCreated.ShouldHaveSingleItem().ShouldBe((Path.GetFullPath(repo), "Planets", "on the GPU please"));

        var noTitle = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.CreateIssue, Target = Verbs.RepoTarget(repo), Args = [" "], Who = "gui" }, Ct)).Response.ShouldNotBeNull();
        noTitle.Error.ShouldNotBeNull().ShouldContain("needs a title");
        var nowhere = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.CreateIssue, Target = Verbs.RepoTarget(Path.Combine(_root, "nope")), Args = ["x"], Who = "gui" }, Ct)).Response.ShouldNotBeNull();
        nowhere.Error.ShouldNotBeNull().ShouldContain("no git checkout");

        // pilot issue create: the title, --body, and the number back.
        var output = new StringWriter();
        (await PilotCommand.RunAsync(["--node-socket", node.SocketPath, "issue", "create", "--repo", repo, "--body", "text", "Rings"], _root, output, new StringWriter(), Ct)).ShouldBe(0);
        output.ToString().ShouldContain("created issue #2");
        node.GitHub.IssuesCreated.ToArray()[1].Body.ShouldBe("text");
    }

    // PIL1862: the watchtower runs outside every repo, so create-issue and create-flight take a repo by name or owner/name, resolved by the node.
    [Fact]
    public async Task CreateIssueAndCreateFlightTakeARepoByOwnerSlashNameAndRefuseAnUnknownOneNamingTheKnownRepos()
    {
        await using var node = await NodeHarness.StartOnModelAsync(Ct, foldersRepoRoot: true);
        node.Repos.ShouldNotBeNull().Seed("tianwen", "https://github.com/SharpAstro/tianwen.git");

        foreach (var given in new[] { "tianwen", "SharpAstro/tianwen" })
        {
            var made = (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.CreateIssue, Target = Verbs.RepoTarget(given), Args = ["Planets"], Who = "gui" }, Ct)).Response.ShouldNotBeNull();
            made.Ok.ShouldBeTrue($"{given}: {made.Error}");
        }
        foreach (var verb in new[] { Verbs.CreateIssue, Verbs.CreateFlight })
        {
            var refused = (await node.Client.SendAsync(new CommandRequest { Verb = verb, Target = Verbs.RepoTarget("SharpAstro/nope"), Args = ["1"], Who = "gui" }, Ct)).Response.ShouldNotBeNull();
            refused.Ok.ShouldBeFalse();
            refused.Error.ShouldNotBeNull().ShouldContain("SharpAstro/nope is no repo this node knows");
            refused.Error.ShouldContain("tianwen");
        }
    }

    private static int Port()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
