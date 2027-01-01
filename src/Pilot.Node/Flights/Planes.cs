using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>One git run: its exit code and what it wrote.</summary>
public sealed record GitRun(int ExitCode, string Output, string Error)
{
    public bool Ok => ExitCode == 0;

    /// <summary>What went wrong, in a line, for a command's error.</summary>
    public string Why => (Error.Trim().Length > 0 ? Error : Output).Trim().Split('\n')[0].Trim();
}

/// <summary>The git calls a plane needs, so a test decides what git says.</summary>
public interface IGit
{
    Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="RunAsync"/> with LFS content smudged, for the one checkout a person builds and runs from (the owner's main
    /// checkout, updated by <see cref="RepoSync"/>): a pointer there would break their next build with nothing to warn.
    /// </summary>
    Task<GitRun> RunSmudgingAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken) =>
        RunAsync(args, cwd, cancellationToken);
}

/// <summary><see cref="IGit"/> by the git CLI on <c>PATH</c>.</summary>
public sealed class GitCli(NodeTraffic? traffic = null, TimeSpan? budget = null) : IGit
{
    private static readonly TimeSpan DefaultBudget = TimeSpan.FromMinutes(2);

    private readonly TimeSpan _budget = budget ?? DefaultBudget;

    /// <summary>A git CLI whose runs get <paramref name="budget"/> before they are killed (a test's seam; the node uses the default).</summary>
    public GitCli(TimeSpan budget) : this(null, budget)
    {
    }

    // A command line over 32767 characters fails to start on Windows; stay well under it.
    private const int MaxPathChars = 24000;

    private readonly NodeTraffic _traffic = traffic ?? NodeTraffic.Shared;

    /// <summary>Whether a git run can use the network, by its verb (options such as <c>-c k=v</c> and <c>-C dir</c> skipped).</summary>
    public static bool UsesNetwork(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (a is "-c" or "-C" or "--git-dir" or "--work-tree" or "--namespace")
            {
                i++;
                continue;
            }
            if (a.StartsWith('-'))
            {
                continue;
            }
            return a switch
            {
                // Offline lfs verbs read and write the local store only (PIL685); pull, fetch and push talk to the server.
                "lfs" => !(i + 1 < args.Count && args[i + 1] is "checkout" or "ls-files" or "status" or "env" or "version"),
                "fetch" or "pull" or "push" or "clone" or "ls-remote" => true,
                "remote" => args.Skip(i + 1).Contains("update"),
                _ => false,
            };
        }
        return false;
    }

    public async Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
    {
        var skipPushCheck = args.Count > 0 && args[0] == "push" && await PushChangesNoLfsAsync(args, cwd, cancellationToken);
        return await RunCoreAsync(args, cwd, skipPushCheck, cancellationToken);
    }

    public Task<GitRun> RunSmudgingAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken) =>
        RunCoreAsync(args, cwd, false, cancellationToken, smudge: true);

    /// <summary>
    /// True when the commits a plain <c>git push [remote [refspec]]</c> would send change no path git says is
    /// <c>filter=lfs</c>, so git-lfs's pre-push upload check has nothing to find. Anything not understood (several
    /// refspecs, a failing or slow git, a command line too long to start) answers false and the check stays.
    /// </summary>
    private async Task<bool> PushChangesNoLfsAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
    {
        var positional = args.Skip(1).Where(a => !a.StartsWith('-')).ToList();
        if (positional.Count is 0 or > 2)
        {
            return false;
        }
        var remote = positional[0];
        var source = positional.Count == 2 ? positional[1].TrimStart('+').Split(':')[0] : "HEAD";
        if (source.Length == 0)
        {
            return false;
        }
        try
        {
            // --cc lists what a merge commit changed against all its parents (plain --name-only prints nothing for a
            // merge), so an LFS path a conflict resolution added still keeps the check. --relative drops paths outside
            // cwd; every caller pushes from the plane's root, where that is none.
            var log = await RunCoreAsync(["log", "-z", "--cc", "--name-only", "--format=", "--relative", source, "--not", $"--remotes={remote}"], cwd, false, cancellationToken);
            if (!log.Ok)
            {
                return false;
            }
            var chunk = new List<string>();
            var chars = 0;
            foreach (var path in log.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct().Append(null))
            {
                if ((path is null || chars + path.Length + 3 > MaxPathChars) && chunk.Count > 0)
                {
                    List<string> attr = ["check-attr", "filter", "--", .. chunk];
                    var run = await RunCoreAsync(attr, cwd, false, cancellationToken);
                    if (!run.Ok || run.Output.Contains(": filter: lfs", StringComparison.Ordinal))
                    {
                        return false;
                    }
                    chunk.Clear();
                    chars = 0;
                }
                if (path is not null)
                {
                    chunk.Add(path);
                    chars += path.Length + 3;
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    /// <summary>The <c>.claude/worktrees</c> folder a cwd is under (the nearest one), or null when it is under none.</summary>
    internal static string? CeilingFor(string cwd)
    {
        // An empty cwd means the process's own folder, which has no worktree ceiling to name; GetFullPath would throw on it.
        if (string.IsNullOrWhiteSpace(cwd))
        {
            return null;
        }
        var dir = new DirectoryInfo(Path.GetFullPath(cwd));
        for (var d = dir; d is { Parent: not null }; d = d.Parent)
        {
            if (d != dir && string.Equals(d.Name, "worktrees", StringComparison.OrdinalIgnoreCase)
                && string.Equals(d.Parent.Name, ".claude", StringComparison.OrdinalIgnoreCase))
            {
                return d.FullName;
            }
        }
        return null;
    }

    private async Task<GitRun> RunCoreAsync(IReadOnlyList<string> args, string cwd, bool skipPushCheck, CancellationToken cancellationToken, bool smudge = false)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in RemoteNames.InFull(args))
        {
            start.ArgumentList.Add(arg);
        }
        // What a commit holds is what its id says, whatever this clone was told to show in its place (git replace).
        start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        // A folder under <repo>/.claude/worktrees that its removal left empty has no .git, so git would walk up to the checkout around it and
        // answer for that (pilot #1564). The ceiling stops the walk at the worktrees folder: an emptied plane fails instead of lying.
        if (CeilingFor(cwd) is { } ceiling)
        {
            start.Environment["GIT_CEILING_DIRECTORIES"] = start.Environment.TryGetValue("GIT_CEILING_DIRECTORIES", out var set) && !string.IsNullOrEmpty(set)
                ? set + Path.PathSeparator + ceiling
                : ceiling;
        }
        // Never a prompt for credentials or an editor: the node has no terminal to show one in.
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        // A read the node makes never writes the repo as a side effect: git status would otherwise refresh the index on disk, which
        // moves the stamp RepoWatch fingerprints to see that nothing changed (so the node's own status read made the next round
        // read again, pilot #794), and takes index.lock beside a person's own git. A command that must lock still does.
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        // The node never reads LFS content itself, so no checkout it makes (plane, review worktree, merge) smudges it:
        // 59 git-lfs runs in 30 minutes were seen on DE1 (2026-10-29), each a transfer the step did not need. The update of
        // the owner's main checkout (RunSmudgingAsync) is the exception, and leaves whatever the environment says.
        if (!smudge)
        {
            start.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
        }
        // git-lfs's pre-push hook honours GIT_LFS_SKIP_PUSH (unlike --no-verify, it leaves a repo's own hooks running).
        if (skipPushCheck)
        {
            start.Environment["GIT_LFS_SKIP_PUSH"] = "1";
        }

        var (process, counted) = await _traffic.StartAsync("git", start, UsesNetwork(args), cancellationToken);
        using var _ = process;
        using var __ = counted;
        // Git never waits on a handle it inherited: its stdin is closed at once.
        process.StandardInput.Close();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(_budget);
        var output = new StringBuilder();
        var error = new StringBuilder();
        // Read by line into builders, so what git said survives a cancel.
        var reads = Task.WhenAll(Pump(process.StandardOutput, output), Pump(process.StandardError, error));
        var exited = false;
        try
        {
            if (!await ProcessContainment.WaitForExitAsync(process, _budget, TimeProvider.System, cancellationToken))
            {
                throw new OperationCanceledException(budget.Token);
            }
            exited = true;
            // Git gone does not close its pipes when a child it left keeps them: that read is on the budget too.
            await reads.WaitAsync(budget.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Git had already exited; only a descendant holds its pipes.
            }
            await Task.WhenAny(reads, Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None));
            var why = cancellationToken.IsCancellationRequested ? "was cancelled" : $"ran past its budget of {_budget.TotalSeconds:0.###}s";
            var state = exited ? "git had exited but its output never closed" : "git had not exited";
            throw new OperationCanceledException(
                $"git {string.Join(' ', args)} in {cwd} {why} ({state}) and was killed. stderr so far: [{Snapshot(error)}] stdout so far: [{Snapshot(output)}]",
                null,
                cancellationToken.IsCancellationRequested ? cancellationToken : budget.Token);
        }
        return new GitRun(process.ExitCode, output.ToString(), error.ToString());
    }

    private static async Task Pump(StreamReader reader, StringBuilder into)
    {
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, CancellationToken.None)) > 0)
        {
            lock (into)
            {
                into.Append(buffer, 0, read);
            }
        }
    }

    private static string Snapshot(StringBuilder text)
    {
        lock (text)
        {
            return text.ToString().Trim();
        }
    }
}

/// <summary>A worktree git lists: its folder, its branch (null when detached) and whether its folder is gone (prunable).</summary>
public sealed record WorktreeEntry(string Path, string? Branch, bool Prunable, string? Head = null);

/// <summary>A plane as made: its repo's main checkout, its branch and worktree, and what the branch was made from.</summary>
public sealed record Plane(string RepoPath, string Branch, string Worktree, string Base);

/// <summary>What a plane is cut from, and why it may be behind origin (null when it is not): <see cref="Planes.ReadRemoteBaseAsync"/>.</summary>
public sealed record RemoteBase(string Ref, string? FetchFailed);

/// <summary>
/// Planes: one worktree and one branch per flight, made from the repo's default branch, so a flight's legs fly in order
/// on one branch and land as one PR, with no merge-order race between a flight's PRs (v1's DIR.Lib #115 and #117,
/// tianwen #1613 and #1617).
/// </summary>
public sealed partial class Planes(IGit git, RemovalQueue? queue = null)
{
    /// <summary>Where what a plane's git could not do is said (the node's log); nowhere until the node wires it.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The folders waiting for a start to remove them; null where a test or a host keeps none.</summary>
    public RemovalQueue? Queue => queue;

    /// <summary>How the removal of a held worktree waits between its tries: a timer (<see cref="Task.Delay(TimeSpan, CancellationToken)"/>); a test swaps in one that returns at once.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Backoff { get; init; } = Task.Delay;

    // What git says on Windows for a worktree a just-ended process (a job shell, git, Defender, a build server) still holds: a
    // file open without sharing ("failed to delete ... Invalid argument"), a folder it sits in ("Directory not empty") or a
    // refused delete ("Permission denied"). Each lets go within seconds, so each is tried again before it is given up as held.
    private static bool IsHeld(string why) =>
        why.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
        || why.Contains("failed to delete", StringComparison.OrdinalIgnoreCase)
        || why.Contains("Invalid argument", StringComparison.OrdinalIgnoreCase)
        || why.Contains("Directory not empty", StringComparison.OrdinalIgnoreCase);

    /// <summary>The git the planes run on, which a landed flight's branch is judged and deleted through (<see cref="LandedBranches"/>).</summary>
    public IGit Git => git;

    /// <summary>The main checkout of the repo <paramref name="path"/> is in, a linked worktree's included; null outside a repo.</summary>
    public async Task<string?> MainCheckoutAsync(string path, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(path))
        {
            return null;
        }
        var common = await git.RunAsync(["rev-parse", "--path-format=absolute", "--git-common-dir"], path, cancellationToken);
        if (!common.Ok)
        {
            return null;
        }
        // The common git dir of a checkout is its .git; the main checkout is the folder it sits in.
        var gitDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(common.Output.Trim()));
        return Path.GetDirectoryName(gitDir);
    }

    /// <summary>
    /// What a plane is cut from and its PR goes into: the remote's default branch (<c>origin/main</c>), fresh from a fetch.
    /// A clone with no <c>origin/HEAD</c> (one made by <c>git init</c> and <c>remote add</c>) has it set from the remote,
    /// else <c>origin/main</c> is taken; never the branch the main checkout happens to be on, which once made two planes
    /// from a feature branch whose PR base was then deleted (PIL124 and PIL126, 2026-10-23). With no origin at all, the
    /// main checkout's branch by name (not HEAD, which inside the plane is the plane's own tip).
    /// </summary>
    public async Task<string> RemoteBaseAsync(string repoPath, CancellationToken cancellationToken) =>
        (await ReadRemoteBaseAsync(repoPath, cancellationToken)).Ref;

    /// <summary><see cref="RemoteBaseAsync"/>, saying as well when what it read may be behind origin: its fetch failed, or git could not say whether there is an origin.</summary>
    public async Task<RemoteBase> ReadRemoteBaseAsync(string repoPath, CancellationToken cancellationToken)
    {
        var origin = await git.RunAsync(["remote", "get-url", "origin"], repoPath, cancellationToken);
        if (!origin.Ok)
        {
            var current = await git.RunAsync(["symbolic-ref", "--short", "HEAD"], repoPath, cancellationToken);
            // Git exits 2 for "no such remote"; any other failure leaves open that there is one.
            return new RemoteBase(current.Ok && current.Output.Trim().Length > 0 ? current.Output.Trim() : "HEAD", origin.ExitCode == 2 ? null : origin.Why);
        }
        // Said, never dropped (#892): a failed fetch leaves the origin refs of the last fetch that went through, so the plane may be cut from
        // a base that is behind (TIA1993's plane was 167 commits behind origin/main).
        var fetch = await git.RunAsync(["fetch", "--quiet", "origin"], repoPath, cancellationToken);
        if (!fetch.Ok)
        {
            await Error.WriteLineAsync($"planes: git fetch origin failed in {repoPath} ({fetch.Why}); the base is read from the last fetch that went through, which may be behind");
        }
        var failed = fetch.Ok ? null : fetch.Why;
        if (await OriginHeadAsync() is { } head)
        {
            return new RemoteBase(head, failed);
        }
        await git.RunAsync(["remote", "set-head", "origin", "--auto"], repoPath, cancellationToken);
        if (await OriginHeadAsync() is { } set)
        {
            return new RemoteBase(set, failed);
        }
        var fallback = (await git.RunAsync(["rev-parse", "--verify", "--quiet", "refs/remotes/origin/main"], repoPath, cancellationToken)).Ok ? "origin/main" : "origin/master";
        return new RemoteBase(fallback, failed);

        async Task<string?> OriginHeadAsync()
        {
            var head = await git.RunAsync(["symbolic-ref", "--short", "refs/remotes/origin/HEAD"], repoPath, cancellationToken);
            return head.Ok && RemoteNames.Short(head.Output) is { Length: > 0 } named ? named : null;
        }
    }

    /// <summary>The branch <paramref name="code"/>'s plane gets (flight/bul101645-sc-101645: only the branch carries the tracker's link).</summary>
    public static string BranchOf(string code, WorkItem? item = null) => $"flight/{code.ToLowerInvariant()}{item?.BranchSuffix}";

    /// <summary>
    /// Makes the plane for <paramref name="code"/> in <paramref name="repoPath"/>, or throws with git's words. <paramref name="read"/> is the base when
    /// the caller has read it already, so it is not fetched twice.
    /// </summary>
    public async Task<Plane> MakeAsync(string repoPath, string code, CancellationToken cancellationToken, WorkItem? item = null, Action<PlaneStart>? beforeAdd = null, RemoteBase? read = null)
    {
        var baseRef = read?.Ref ?? await RemoteBaseAsync(repoPath, cancellationToken);

        // The folder is the code alone; only the branch carries the tracker's link (flight/bul101645-sc-101645).
        var name = code.ToLowerInvariant();
        var branch = BranchOf(code, item);
        var worktree = Path.Combine(repoPath, ".claude", "worktrees", name);
        if (beforeAdd is not null && await StartOfAsync(repoPath, worktree, branch, baseRef, cancellationToken) is { } start)
        {
            beforeAdd(start);
        }
        var add = await git.RunAsync(["worktree", "add", "--no-track", "-b", branch, worktree, baseRef], repoPath, cancellationToken);
        if (!add.Ok)
        {
            throw new FlightException($"git could not make {code}'s plane: {add.Why}");
        }
        PlaneSettings.DisableRepoMcpServers(worktree);
        await LfsFill.FillAsync(git, worktree, cancellationToken);
        await PlaneSubmodules.SyncAsync(git, worktree, cancellationToken);
        return new Plane(repoPath, branch, worktree, baseRef);
    }

    /// <summary>
    /// Makes the plane of a flight another node pushed (#376): its <paramref name="branch"/> fetched from origin, and a worktree
    /// of the code's folder checked out at the pushed head. A local branch of that name left from an earlier stay is moved up to
    /// the pushed head when that only fast-forwards it; one with commits origin lacks is refused, never overwritten. Throws with git's words.
    /// </summary>
    public async Task<Plane> MakeFromBranchAsync(string repoPath, string code, string branch, string baseRef, CancellationToken cancellationToken)
    {
        var fetch = await git.RunAsync(["fetch", "--quiet", "origin", $"+refs/heads/{branch}:refs/remotes/origin/{branch}"], repoPath, cancellationToken);
        if (!fetch.Ok)
        {
            throw new FlightException($"{branch} is not on origin of {repoPath}, so {code}'s plane cannot be made from it: {fetch.Why}");
        }
        var pushed = $"origin/{branch}";
        var worktree = Path.Combine(repoPath, ".claude", "worktrees", code.ToLowerInvariant());
        var local = await git.RunAsync(["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"], repoPath, cancellationToken);
        if (local.Ok && !(await git.RunAsync(["merge-base", "--is-ancestor", $"refs/heads/{branch}", pushed], repoPath, cancellationToken)).Ok)
        {
            throw new FlightException($"{repoPath} has a branch {branch} with commits that {pushed} lacks: it is not overwritten, so {code}'s plane is not made from it");
        }
        var add = await git.RunAsync(["worktree", "add", "--no-track", local.Ok ? "-B" : "-b", branch, worktree, pushed], repoPath, cancellationToken);
        if (!add.Ok)
        {
            throw new FlightException($"git could not make {code}'s plane from {pushed}: {add.Why}");
        }
        PlaneSettings.DisableRepoMcpServers(worktree);
        await LfsFill.FillAsync(git, worktree, cancellationToken);
        await PlaneSubmodules.SyncAsync(git, worktree, cancellationToken);
        return new Plane(repoPath, branch, worktree, baseRef);
    }

    /// <summary>
    /// Whether <paramref name="folder"/> exists and holds a <c>.git</c> file or directory of its own. A git run in a folder with no .git answers for the
    /// checkout around it (a removal that left the folder empty is read as the main checkout, pilot #1564); a .git entry stops git's discovery there.
    /// </summary>
    public static bool IsCheckout(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return false;
        }
        var dotGit = Path.Combine(folder, ".git");
        return File.Exists(dotGit) || Directory.Exists(dotGit);
    }

    /// <summary>Whether the plane at <paramref name="worktree"/> exists and has <paramref name="sha"/> in its history (its head, or a commit flown on since).</summary>
    public async Task<bool> HasCommitAsync(string worktree, string sha, CancellationToken cancellationToken) =>
        Directory.Exists(worktree) && (await git.RunAsync(["merge-base", "--is-ancestor", sha, "HEAD"], worktree, cancellationToken)).Ok;

    /// <summary>Whether git has <paramref name="worktree"/> as a worktree of the repo, not merely a folder there.</summary>
    public async Task<bool> IsRegisteredAsync(string repoPath, string worktree, CancellationToken cancellationToken)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var wanted = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktree));
        // A torn-down one is still listed, marked prunable: that is gone.
        return await WorktreesAsync(repoPath, cancellationToken) is { } listed
            && listed.FirstOrDefault(w => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(w.Path)), wanted, comparison)) is { Prunable: false };
    }

    /// <summary>
    /// The repo's worktrees as <c>git worktree list --porcelain</c> says them, the main checkout first; null when git
    /// cannot list them.
    /// </summary>
    public async Task<IReadOnlyList<WorktreeEntry>?> WorktreesAsync(string repoPath, CancellationToken cancellationToken)
    {
        var list = await git.RunAsync(["worktree", "list", "--porcelain"], repoPath, cancellationToken);
        if (!list.Ok)
        {
            return null;
        }
        var entries = new List<WorktreeEntry>();
        // One block per worktree, blank-line separated.
        foreach (var block in list.Output.Replace("\r", "", StringComparison.Ordinal).Split("\n\n"))
        {
            var lines = block.Split('\n');
            if (lines.FirstOrDefault(l => l.StartsWith("worktree ", StringComparison.Ordinal)) is not { } head)
            {
                continue;
            }
            var branch = lines.FirstOrDefault(l => l.StartsWith("branch ", StringComparison.Ordinal)) is { } b ? b["branch ".Length..].Trim() : null;
            entries.Add(new WorktreeEntry(head["worktree ".Length..].Trim(),
                branch is not null && branch.StartsWith("refs/heads/", StringComparison.Ordinal) ? branch["refs/heads/".Length..] : branch,
                lines.Any(l => l.StartsWith("prunable", StringComparison.Ordinal)),
                lines.FirstOrDefault(l => l.StartsWith("HEAD ", StringComparison.Ordinal)) is { } h ? h["HEAD ".Length..].Trim() : null));
        }
        return entries;
    }

    /// <summary>How long an answer of <see cref="DefaultRefAsync"/> is kept at most, whatever the files say: a net under a read that could not see what it missed.</summary>
    public TimeSpan DefaultRefMaxAge { get; init; } = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, CachedDefaultRef> _defaultRefs = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private sealed record CachedDefaultRef(string Fingerprint, string? Ref, long Stamp);

    /// <summary>
    /// The remote's default branch as last fetched (<c>origin/main</c>), read without a fetch; null when the repo has no origin to say.
    /// Kept per repo while the files that answer it are as they were (<c>refs/remotes/origin/HEAD</c>, <c>packed-refs</c>, and
    /// whether <c>origin/main</c> and <c>origin/master</c> exist), so a read that finds them the same starts no git: the node
    /// asked three times in a round per repo, 7,000 git starts an hour in all (pilot #794). A repo whose files cannot be read as a
    /// fingerprint (no <c>HEAD</c>, an IO error, <c>reftable</c> refs) is asked of git each time, and so is any answer older than
    /// <see cref="DefaultRefMaxAge"/>. A null answer (no origin yet) is kept the same way.
    /// </summary>
    public async Task<string?> DefaultRefAsync(string repoPath, CancellationToken cancellationToken)
    {
        // Taken before git is asked: a ref that moves during the read leaves a fingerprint the next read will not match.
        var fingerprint = GitLayout.Of(repoPath)?.DefaultRefFingerprint();
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoPath));
        if (fingerprint is not null && _defaultRefs.TryGetValue(key, out var kept) && kept.Fingerprint == fingerprint
            && Stopwatch.GetElapsedTime(kept.Stamp) < DefaultRefMaxAge)
        {
            return kept.Ref;
        }
        var resolved = await ResolveDefaultRefAsync(repoPath, cancellationToken);
        if (fingerprint is null)
        {
            _defaultRefs.TryRemove(key, out _);
        }
        else
        {
            _defaultRefs[key] = new CachedDefaultRef(fingerprint, resolved, Stopwatch.GetTimestamp());
        }
        return resolved;
    }

    private async Task<string?> ResolveDefaultRefAsync(string repoPath, CancellationToken cancellationToken)
    {
        var head = await git.RunAsync(["symbolic-ref", "--short", "refs/remotes/origin/HEAD"], repoPath, cancellationToken);
        if (head.Ok && RemoteNames.Short(head.Output) is { Length: > 0 } named)
        {
            return named;
        }
        foreach (var guess in new[] { "origin/main", "origin/master" })
        {
            if ((await git.RunAsync(["rev-parse", "--verify", "--quiet", $"refs/remotes/{guess}"], repoPath, cancellationToken)).Ok)
            {
                return guess;
            }
        }
        return null;
    }

    /// <summary>The commits <paramref name="path"/>'s HEAD is ahead of and behind <paramref name="baseRef"/>; null when git cannot count them.</summary>
    public async Task<(int Ahead, int Behind)?> AheadBehindAsync(string path, string baseRef, CancellationToken cancellationToken)
    {
        // Left is what only the base has (behind), right what only HEAD has (ahead).
        var count = await git.RunAsync(["rev-list", "--left-right", "--count", $"{baseRef}...HEAD"], path, cancellationToken);
        var parts = count.Ok ? count.Output.Split(['\t', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries) : [];
        return parts.Length == 2 && int.TryParse(parts[0], out var behind) && int.TryParse(parts[1], out var ahead) ? (ahead, behind) : null;
    }

    /// <summary>The diff of <paramref name="path"/>'s HEAD against <paramref name="baseRef"/> as a PR shows it (three dots); null when git cannot say.</summary>
    public async Task<(int Files, int Added, int Removed)?> DiffStatAsync(string path, string baseRef, CancellationToken cancellationToken)
    {
        var numstat = await git.RunAsync(["diff", "--numstat", $"{baseRef}...HEAD"], path, cancellationToken);
        if (!numstat.Ok)
        {
            return null;
        }
        var files = 0;
        var added = 0;
        var removed = 0;
        foreach (var row in numstat.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = row.Split('\t');
            if (parts.Length < 3)
            {
                continue;
            }
            files++;
            // A binary file is "-" and "-": a file, no lines.
            added += int.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var a) ? a : 0;
            removed += int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var r) ? r : 0;
        }
        return (files, added, removed);
    }

    /// <summary>
    /// Whether <paramref name="path"/> holds changes not committed; null when git cannot say. For a main checkout,
    /// <paramref name="withoutPlanes"/> leaves out <c>.claude/worktrees</c>, which holds the planes and is no change of its own.
    /// </summary>
    public async Task<bool?> IsDirtyAsync(string path, CancellationToken cancellationToken, bool withoutPlanes = false, bool trackedOnly = false)
    {
        // trackedOnly leaves untracked files out: git itself refuses a fast-forward that would overwrite one.
        List<string> args = ["status", "--porcelain"];
        if (trackedOnly)
        {
            args.Add("--untracked-files=no");
        }
        if (withoutPlanes)
        {
            args.AddRange(["--", ".", ":(exclude).claude/worktrees"]);
        }
        var status = await git.RunAsync(args, path, cancellationToken);
        return status.Ok ? status.Output.Trim().Length > 0 : null;
    }

    /// <summary>
    /// Makes sure the plane's worktree is there, on its branch, before a worker is sent into it. Claude Code tears down a
    /// worktree it entered with <c>-w</c> when that session's job ends by itself (its <c>rm</c>: "and its worktree when
    /// that is safe"), keeping the branch; and <c>-w</c> into a name with no worktree makes a new one on a new branch. The
    /// branch is the plane: a missing worktree is checked out from it again, and a leftover folder of a torn-down one
    /// goes first.
    /// </summary>
    public async Task EnsureAsync(string repoPath, string worktree, string branch, CancellationToken cancellationToken)
    {
        if (await IsRegisteredAsync(repoPath, worktree, cancellationToken))
        {
            return;
        }
        await git.RunAsync(["worktree", "prune"], repoPath, cancellationToken);
        // A folder queued for removal is tried once more first; still held, it is said as such.
        if (queue is not null && queue.Contains(worktree) && !queue.TryOne(worktree))
        {
            throw new FlightException($"{worktree} is queued for removal at the node's next start and a process still holds it; the plane cannot be checked out there until it lets go");
        }
        DeleteLeftover(worktree);
        var add = await git.RunAsync(["worktree", "add", worktree, branch], repoPath, cancellationToken);
        if (!add.Ok)
        {
            throw new FlightException($"git could not check out the plane {branch} at {worktree} again: {add.Why}");
        }
        PlaneSettings.DisableRepoMcpServers(worktree);
        await LfsFill.FillAsync(git, worktree, cancellationToken);
        await PlaneSubmodules.SyncAsync(git, worktree, cancellationToken);
    }

    /// <summary>
    /// A worktree at <paramref name="worktree"/> detached at <paramref name="commit"/>, made afresh: a PR review's, pinned at
    /// the head it reviews, so nothing pushed after moves it. Whatever was there before goes first.
    /// </summary>
    /// <returns>The folder the worktree was made in: <paramref name="worktree"/>, or a sibling of it (<c>-2</c>, <c>-3</c>) when that one is held and queued for removal.</returns>
    public async Task<string> PinAsync(string repoPath, string worktree, string commit, CancellationToken cancellationToken)
    {
        // A path in the queue is tried once more before it is used.
        queue?.TryOne(worktree);
        if (queue is null || !queue.Contains(worktree))
        {
            if (await RemoveAsync(repoPath, worktree, cancellationToken, force: true) is { } held)
            {
                if (queue is null)
                {
                    throw new FlightException(held);
                }
                queue.Add(worktree, RemovalQueue.ReviewKind, Path.GetFileName(worktree), held);
            }
        }
        var path = worktree;
        for (var n = 2; queue is not null && queue.Contains(path); n++)
        {
            path = $"{worktree}-{n}";
            // A sibling left by an earlier hold is cleared if it can be.
            if (Directory.Exists(path) && !queue.Contains(path))
            {
                if (await RemoveAsync(repoPath, path, cancellationToken, force: true) is { } siblingHeld)
                {
                    queue.Add(path, RemovalQueue.ReviewKind, Path.GetFileName(path), siblingHeld);
                }
            }
        }
        Directory.CreateDirectory(PathFolder.Of(path));
        // A folder the queue already deleted can still be registered, its remove having failed while held.
        await git.RunAsync(["worktree", "prune"], repoPath, cancellationToken);
        var add = await git.RunAsync(["worktree", "add", "--detach", path, commit], repoPath, cancellationToken);
        if (!add.Ok)
        {
            throw new FlightException($"git could not check out {CommitRefs.Short(commit)} at {path}: {add.Why}");
        }
        PlaneSettings.DisableRepoMcpServers(path);
        await LfsFill.FillAsync(git, path, cancellationToken);
        return path;
    }

    /// <summary>
    /// Makes the worktree at <paramref name="worktree"/> detached at <paramref name="commit"/>, for a branch that is checked out
    /// in another worktree and so cannot be checked out twice. A leftover folder of a torn-down one goes first, as in <see cref="EnsureAsync"/>.
    /// </summary>
    public async Task DetachAsync(string repoPath, string worktree, string commit, CancellationToken cancellationToken)
    {
        if (await IsRegisteredAsync(repoPath, worktree, cancellationToken))
        {
            if (await RemoveAsync(repoPath, worktree, cancellationToken, force: true) is { } held)
            {
                throw new FlightException(held);
            }
        }
        await git.RunAsync(["worktree", "prune"], repoPath, cancellationToken);
        if (queue is not null && queue.Contains(worktree) && !queue.TryOne(worktree))
        {
            throw new FlightException($"{worktree} is queued for removal at the node's next start and a process still holds it; the plane cannot be checked out there until it lets go");
        }
        DeleteLeftover(worktree);
        var add = await git.RunAsync(["worktree", "add", "--detach", worktree, commit], repoPath, cancellationToken);
        if (!add.Ok)
        {
            throw new FlightException($"git could not check out {CommitRefs.Short(commit)} detached at {worktree}: {add.Why}");
        }
        PlaneSettings.DisableRepoMcpServers(worktree);
        await LfsFill.FillAsync(git, worktree, cancellationToken);
    }

    /// <summary>Removes the folder of a worktree git no longer has: what a torn-down worktree leaves when a file was held.</summary>
    private static void DeleteLeftover(string worktree)
    {
        if (!Directory.Exists(worktree))
        {
            return;
        }
        try
        {
            foreach (var file in Directory.EnumerateFiles(worktree, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(worktree, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FlightException($"{worktree} is left over from a worktree git no longer has, and could not be removed: {ex.Message}");
        }
    }

    /// <summary>
    /// The plane's commits whose change is nowhere else: on no remote branch, and not in <paramref name="mainRef"/> by
    /// patch (a rebase-merged commit is in main under another id; a squash-merged one is not, so it counts while its
    /// branch is gone from the remote). Their subjects, oldest first; empty when every commit is pushed or merged, or the
    /// plane cannot be read.
    /// </summary>
    public async Task<IReadOnlyList<string>> UnlandedAsync(string worktree, string mainRef, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(worktree))
        {
            return [];
        }
        await git.RunAsync(["fetch", "--quiet", "origin"], worktree, cancellationToken);
        var unpushed = await git.RunAsync(["rev-list", "--reverse", "HEAD", "--not", "--remotes"], worktree, cancellationToken);
        var cherry = await git.RunAsync(["cherry", mainRef, "HEAD"], worktree, cancellationToken);
        if (!unpushed.Ok || !cherry.Ok)
        {
            return [];
        }
        var notInMain = cherry.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.StartsWith('+')).Select(l => l[1..].Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var loose = new List<string>();
        if (notInMain.Count > 0 && await ContentInMainAsync(worktree, mainRef, cancellationToken))
        {
            return loose;
        }
        foreach (var sha in unpushed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(notInMain.Contains))
        {
            var subject = await git.RunAsync(["log", "-1", "--format=%h %s", sha], worktree, cancellationToken);
            loose.Add(subject.Ok ? subject.Output.Trim() : sha[..Math.Min(9, sha.Length)]);
        }
        return loose;
    }

    /// <summary>
    /// The plane's head, and its commits whose change is not in <paramref name="mainRef"/> (<c>git cherry</c>, so a commit
    /// rebased into main counts as in), as <c>&lt;short sha&gt; &lt;subject&gt;</c>; null head when the plane is gone.
    /// </summary>
    public async Task<(string? Head, IReadOnlyList<string> Commits)> NotInMainAsync(string worktree, string mainRef, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(worktree))
        {
            return (null, []);
        }
        var head = await git.RunAsync(["rev-parse", "HEAD"], worktree, cancellationToken);
        var cherry = await git.RunAsync(["cherry", mainRef, "HEAD"], worktree, cancellationToken);
        if (!head.Ok || !cherry.Ok)
        {
            return (null, []);
        }
        var commits = new List<string>();
        var notIn = cherry.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l.StartsWith('+')).Select(l => l[1..].Trim()).ToList();
        if (notIn.Count > 0 && await ContentInMainAsync(worktree, mainRef, cancellationToken))
        {
            return (head.Output.Trim(), commits);
        }
        foreach (var sha in notIn)
        {
            var subject = await git.RunAsync(["log", "-1", "--format=%h %s", sha], worktree, cancellationToken);
            commits.Add(subject.Ok ? subject.Output.Trim() : sha[..Math.Min(9, sha.Length)]);
        }
        return (head.Output.Trim(), commits);
    }

    /// <summary>
    /// Whether everything the plane changed since it left <paramref name="mainRef"/> is in it by content. A PR laid on its base and
    /// rebase-merged, or squash-merged, is in main as one commit under another id, so <c>git cherry</c> cannot match the plane's older
    /// commits one by one; its content is what says it landed. First the files it touched are the same in both; else, as main may have
    /// changed those files again since (PIL891, squash-merged as #929, then main's #935 edited NodeApp.Services.cs), a merge of the
    /// plane into main changes nothing: <c>git merge-tree</c>'s tree is main's own. False when git cannot say.
    /// </summary>
    private async Task<bool> ContentInMainAsync(string worktree, string mainRef, CancellationToken cancellationToken)
    {
        var mergeBase = await git.RunAsync(["merge-base", mainRef, "HEAD"], worktree, cancellationToken);
        if (!mergeBase.Ok)
        {
            return false;
        }
        var names = await git.RunAsync(["diff", "--name-only", mergeBase.Output.Trim(), "HEAD"], worktree, cancellationToken);
        if (!names.Ok)
        {
            return false;
        }
        var files = names.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (files.Length == 0)
        {
            return true;
        }
        if ((await git.RunAsync(["diff", "--quiet", mainRef, "HEAD", "--", .. files], worktree, cancellationToken)).Ok)
        {
            return true;
        }
        var merged = await git.RunAsync(["merge-tree", "--write-tree", "--no-messages", mainRef, "HEAD"], worktree, cancellationToken);
        var mainTree = await git.RunAsync(["rev-parse", mainRef + "^{tree}"], worktree, cancellationToken);
        return merged.Ok && mainTree.Ok && merged.Output.Split('\n', StringSplitOptions.TrimEntries)[0] is { Length: > 0 } tree
            && string.Equals(tree, mainTree.Output.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The plane's own commits past <paramref name="head"/> (subjects, oldest first): what a merge at that head left out. A merge of
    /// <paramref name="mainRef"/> into the plane, and main's own commits it brought, are not the plane's work and are left out, as is
    /// a commit main holds by patch (cherry-picked into a follow-up PR). PIL819's ring counted three "past it" where one was its own:
    /// PIL804's commit from main, the merge of main, and the review-notes commit that missed the merge.
    /// </summary>
    public async Task<IReadOnlyList<string>> PastAsync(string worktree, string head, string mainRef, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(worktree))
        {
            return [];
        }
        var main = await MainRefAsync(worktree, mainRef, cancellationToken);
        var past = await git.RunAsync(["rev-list", "--reverse", "--no-merges", "HEAD", $"^{head}", $"^{main}"], worktree, cancellationToken);
        if (!past.Ok)
        {
            return [];
        }
        var cherry = await git.RunAsync(["cherry", main, "HEAD"], worktree, cancellationToken);
        var notInMain = cherry.Ok
            ? cherry.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l.StartsWith('+')).Select(l => l[1..].Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var own = new List<string>();
        foreach (var sha in past.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (notInMain is not null && !notInMain.Contains(sha))
            {
                continue;
            }
            var subject = await git.RunAsync(["log", "-1", "--format=%h %s", sha], worktree, cancellationToken);
            own.Add(subject.Ok ? subject.Output.Trim() : sha[..Math.Min(9, sha.Length)]);
        }
        return own;
    }

    /// <summary>The remote's copy of <paramref name="mainRef"/> when the plane has it (<c>origin/main</c> for <c>main</c>), else the name as given.</summary>
    private async Task<string> MainRefAsync(string worktree, string mainRef, CancellationToken cancellationToken)
    {
        if (mainRef.Contains('/'))
        {
            return mainRef;
        }
        var remote = $"origin/{mainRef}";
        return (await git.RunAsync(["rev-parse", "--verify", "--quiet", remote], worktree, cancellationToken)).Ok ? remote : mainRef;
    }

    /// <summary>
    /// Whether <paramref name="commit"/> (a merge commit, however the PR was merged: squash, rebase or merge commit all leave one tree
    /// behind) holds the plane's HEAD: the two trees equal (each resolved with <c>rev-parse '&lt;sha&gt;^{tree}'</c>), or, when main
    /// moved since the plane last took it, every file the plane changed the same in the commit. The commit
    /// is fetched first when the plane lacks it. True or false when both trees were read; else null and <c>Said</c> is
    /// why they could not be (the card says it).
    /// </summary>
    public async Task<(bool? Same, string? Said)> HeadTreeIsAsync(string worktree, string commit, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(worktree))
        {
            return (null, "its plane is gone");
        }
        if (!(await git.RunAsync(["cat-file", "-e", $"{commit}^{{commit}}"], worktree, cancellationToken)).Ok)
        {
            await git.RunAsync(["fetch", "--quiet", "origin"], worktree, cancellationToken);
        }
        var merged = await git.RunAsync(["rev-parse", $"{commit}^{{tree}}"], worktree, cancellationToken);
        if (!merged.Ok)
        {
            return (null, $"the merge commit {CommitRefs.Short(commit)} could not be read here");
        }
        var plane = await git.RunAsync(["rev-parse", "HEAD^{tree}"], worktree, cancellationToken);
        if (!plane.Ok)
        {
            return (null, "its plane's tree could not be read");
        }
        if (string.Equals(merged.Output.Trim(), plane.Output.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return (true, null);
        }
        // The trees differ. When main moved after the plane last took it, the squash holds the plane's work and main's too, so equal
        // trees are too strict: the merge holds the plane's work when every file the plane changed since the merge's parent (its
        // merge-base with the plane) reads the same in the merge. A file main changed as well differs, so that stays a "no".
        var parent = await git.RunAsync(["rev-parse", $"{commit}^"], worktree, cancellationToken);
        if (!parent.Ok)
        {
            return (false, null);
        }
        var mergeBase = await git.RunAsync(["merge-base", "HEAD", parent.Output.Trim()], worktree, cancellationToken);
        if (!mergeBase.Ok)
        {
            return (false, null);
        }
        var mine = await git.RunAsync(["diff", "--name-only", "--no-renames", mergeBase.Output.Trim(), "HEAD"], worktree, cancellationToken);
        var apart = await git.RunAsync(["diff", "--name-only", "--no-renames", "HEAD", commit], worktree, cancellationToken);
        if (!mine.Ok || !apart.Ok)
        {
            return (null, "the plane's changes could not be compared with the merge's");
        }
        var changed = mine.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        return (!apart.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(changed.Contains), null);
    }

    /// <summary>
    /// The plane HEAD's commits that <c>refs/remotes/origin/&lt;branch&gt;</c> does not hold, newest first, as <c>&lt;short sha&gt; &lt;subject&gt;</c>:
    /// what a push of the flight's branch would send. Null when the branch was never pushed (no tracking ref, so unpushed commits are
    /// normal) or the plane cannot be read; empty when everything is up. It reads the local tracking ref and never fetches, so a Stop
    /// hook stays fast; a ref a little stale errs towards a nudge the next push settles.
    /// </summary>
    public async Task<IReadOnlyList<string>?> UnpushedAsync(string worktree, string branch, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(worktree))
        {
            return null;
        }
        var tracking = $"refs/remotes/origin/{branch}";
        var exists = await git.RunAsync(["rev-parse", "--verify", "--quiet", tracking], worktree, cancellationToken);
        if (!exists.Ok)
        {
            return null;
        }
        var log = await git.RunAsync(["log", "--format=%h %s", $"{tracking}..HEAD"], worktree, cancellationToken);
        return log.Ok ? log.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;
    }

    /// <summary>Whether the plane holds changes not committed, in a line, or null when it is clean (or gone).</summary>
    public async Task<string?> UncommittedAsync(string worktree, CancellationToken cancellationToken)
    {
        return Describe(await UncommittedFilesAsync(worktree, cancellationToken));
    }

    /// <summary>The one-line account of <paramref name="lines"/> (porcelain lines), or null when there are none.</summary>
    public static string? Describe(IReadOnlyList<string> lines) =>
        lines.Count == 0 ? null : $"{lines.Count} file{(lines.Count == 1 ? "" : "s")} not committed ({string.Join(", ", lines.Take(3).Select(l => l.Trim()))}{(lines.Count > 3 ? ", ..." : "")})";

    /// <summary>
    /// The path a <c>git status --porcelain</c> line names, from the worktree's root (a rename's new one). The line is two status letters,
    /// a space, then the path, so it is read untrimmed: a file changed only in the worktree starts with a space (<c> M src/a.cs</c>), and a
    /// trimmed line would lose its path's first letter (pilot #1567's card read <c>rc/</c> for <c>src/</c>).
    /// </summary>
    public static string PorcelainPath(string line)
    {
        var p = line.Length > 3 ? line[3..] : line;
        if (p.Contains(" -> ", StringComparison.Ordinal))
        {
            p = p[(p.LastIndexOf(" -> ", StringComparison.Ordinal) + 4)..];
        }
        return p.Trim().Trim('"').TrimEnd('/', '\\');
    }

    /// <summary>The plane's changes not committed, one porcelain line each (<c>?? stray.txt</c>); none when it is clean, gone or unreadable.</summary>
    public async Task<IReadOnlyList<string>> UncommittedFilesAsync(string worktree, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(worktree))
        {
            return [];
        }
        // -uall: real git folds an untracked folder into one "?? dir/" line, which would name a folder, not the files in it.
        var status = await git.RunAsync(["status", "--porcelain", "-uall"], worktree, cancellationToken);
        return status.Ok ? status.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries) : [];
    }

    /// <summary>
    /// Removes a landed plane's worktree, keeping its branch. Refuses one with changes not committed: its work would go
    /// with it. A worktree already gone, or torn down by Claude Code, is fine.
    /// </summary>
    /// <param name="force">Removes it whatever it holds: a review's worktree, where nothing is anyone's work.</param>
    /// <returns>Null when the plane is gone; else why its folder is still there (something holds it), which the caller says.</returns>
    public async Task<string?> RemoveAsync(string repoPath, string worktree, CancellationToken cancellationToken, bool force = false)
    {
        if (!Directory.Exists(worktree) || !await IsRegisteredAsync(repoPath, worktree, cancellationToken))
        {
            await git.RunAsync(["worktree", "prune"], repoPath, cancellationToken);
            try
            {
                DeleteLeftover(worktree);
            }
            catch (FlightException ex)
            {
                // A folder git no longer has, still held: the flight lands all the same, as it holds nothing of git's,
                // but the folder is said, never left in silence.
                return ex.Message;
            }
            return null;
        }
        if (!force)
        {
            var status = await git.RunAsync(["status", "--porcelain"], worktree, cancellationToken);
            if (!status.Ok)
            {
                throw new FlightException($"git could not read {worktree}: {status.Why}");
            }
            if (status.Output.Trim().Length > 0)
            {
                throw new FlightException($"{worktree} holds changes not committed; commit them, then land it");
            }
        }
        // A worker's claude -w locks the worktree it enters; a clean one is let go before it is removed.
        await git.RunAsync(["worktree", "unlock", worktree], repoPath, cancellationToken);
        GitRun remove;
        var tries = 0;
        while (!(remove = await git.RunAsync(force ? ["worktree", "remove", "--force", worktree] : ["worktree", "remove", worktree], repoPath, cancellationToken)).Ok)
        {
            // git removes a worktree with submodules only with --force, clean or not; this one was found clean above
            // (PDF439's plane kept the flight from landing, SE1 2026-10-29).
            if (!force && remove.Why.Contains("containing submodules", StringComparison.OrdinalIgnoreCase))
            {
                force = true;
                continue;
            }
            // Torn down under us between the look and the remove: as gone as it gets.
            if (remove.Why.Contains("is not a working tree", StringComparison.OrdinalIgnoreCase))
            {
                await git.RunAsync(["worktree", "prune"], repoPath, cancellationToken);
                try
                {
                    DeleteLeftover(worktree);
                }
                catch (FlightException ex)
                {
                    return ex.Message;
                }
                return null;
            }
            // A worker or a job stopped a moment ago can still hold a file open on Windows: give it a few seconds.
            var held = IsHeld(remove.Why);
            if (++tries >= 5 || !held)
            {
                var message = $"git could not remove {worktree}: {remove.Why}";
                // Still held after the wait: with a queue it is the queue's to remove at the next start.
                if (queue is not null && held)
                {
                    return message;
                }
                throw new FlightException(message);
            }
            // A timer, not a wait on the job tree's exit: BenchRun removes only after the job has ended (its tree is gone),
            // and what still holds a file then (Defender, git's own children, a build server) is no process the node can await.
            await Backoff(TimeSpan.FromSeconds(1), cancellationToken);
        }
        // git removed the worktree but, on Windows, leaves its folder when a process still sits in it (a session's
        // working folder): empty and unregistered, it would stay for good (pil173, pil187, SE1 2026-10-25).
        try
        {
            DeleteLeftover(worktree);
        }
        catch (FlightException ex)
        {
            return ex.Message;
        }
        return null;
    }
}

/// <summary>
/// A refusal whose card is raised already where it was made (the author-holds notice of PIL1341): a catch that would ring its own card for it
/// raises none, so the person is told once.
/// </summary>
public class AnnouncedFlightException(string message) : FlightException(message);

/// <summary>A fixer not started because none is needed: one works on the PR, or the PR is merged or closed. No failure, so no card: node.log has the line.</summary>
public sealed class NoFixerNeededException(string message) : AnnouncedFlightException(message);

/// <summary>A flight command that could not be done, with why: the command's error.</summary>
public class FlightException(string message) : Exception(message)
{
    /// <summary>The class of a merge refusal, given where it was made (<see cref="MergeRefusals"/>); null for an exception that is no merge refusal or was given none.</summary>
    public virtual MergeRefusal? Refusal => null;
}

/// <summary>What blocks a start, when the launcher knows it (PIL191): every start with the same cause is a line on one card.</summary>
public enum StartCauseKind
{
    /// <summary>claude's answer says the folder the start ran in is not trusted by Claude Code.</summary>
    UntrustedFolder,

    /// <summary>claude could not be run at all (not found, or the system refused it).</summary>
    ClaudeNotRunnable,
}

/// <summary>
/// A start that failed for a cause the launcher knows. <see cref="Folder"/> is the exact folder the start ran in, never a parent: Claude Code
/// takes no parent folder's trust (ClaudeTrust.Covering, TIA1821). Null for claude that cannot be run (the node's, not a folder's).
/// </summary>
public sealed class StartCauseException(StartCauseKind cause, string? folder, string message) : FlightException(message)
{
    public StartCauseKind Cause { get; } = cause;

    public string? Folder { get; } = folder;
}

/// <summary>A landing refused because the same flight is being landed already (pilot #1055): the landing under way lands it or leaves it flying for the next look, so no ring is raised for the refusal.</summary>
public sealed class AlreadyLandingException(string message) : FlightException(message);

/// <summary>A landing refused after the merge because the plane holds work of its own the merge left out: the commits, to open a PR with.</summary>
public sealed class LeftOutCommitsException(string message, IReadOnlyList<string> commits) : FlightException(message)
{
    /// <summary>The plane's own commits past the merged head, as <c>&lt;short sha&gt; &lt;subject&gt;</c>, oldest first.</summary>
    public IReadOnlyList<string> Commits { get; } = commits;
}

/// <summary>GitHub's rate limit stopped a call: <see cref="ResetAt"/> is when its points come back, null when gh could not say.</summary>
public sealed class RateLimitedException(string message, DateTimeOffset? resetAt) : FlightException(message)
{
    public DateTimeOffset? ResetAt { get; } = resetAt;

    /// <summary>A rate limit on the merge path passes by itself: the node waits for the reset and asks again (<see cref="MergeRefusals.RateLimited"/>).</summary>
    public override MergeRefusal? Refusal => MergeRefusals.RateLimited;
}

/// <summary>GitHub could not be reached (a network drop, no answer at all): it passes by itself, so the node asks again and rings nobody (#1934).</summary>
public sealed class GitHubUnreachableException(string message) : FlightException(Said(message))
{
    /// <summary>The words every such refusal carries: that GitHub cannot be reached and that the node asks again. gh's own text, which has neither, keeps its words and gets them added.</summary>
    internal const string Says = "GitHub cannot be reached, and the node asks again";

    private static string Said(string message) =>
        message.Contains("GitHub cannot be reached", StringComparison.Ordinal) ? message : $"{message} ({Says})";

    /// <summary>An outage on the merge path passes by itself: the node asks again (<see cref="MergeRefusals.Passing"/>).</summary>
    public override MergeRefusal? Refusal => MergeRefusals.Passing;
}
