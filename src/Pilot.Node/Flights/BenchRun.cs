using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// <c>pilot bench</c> (PIL675): a benchmark on a ref, or on a baseline and a candidate measured back to back, run with the node to
/// itself (one <see cref="JobKind.Bench"/> job) and posted as a card and, when asked, as a PR comment.
/// <para>
/// Each ref is checked out in a detached worktree of its own under the repo's <c>.claude/worktrees</c>, so BenchmarkDotNet finds the one
/// project of the ref and nothing else. The job runs, per ref in order baseline then candidate and inside its worktree, the repo's fetch
/// step and then the benchmark command, after a marker line naming the ref so the log reads in sections. When the job ends however it ends,
/// the <c>*-report-github.md</c> tables each worktree's BenchmarkDotNet left are gathered into one body, the body goes on a
/// <see cref="CardKind"/> card and the PR, and the worktrees are removed. A node that stops while the job runs leaves the worktrees (and
/// the post) undone; the next bench picks free names beside them.
/// </para>
/// </summary>
public sealed class BenchRun(NodeState state, NodeOptions options, RepoCatalog repos, Planes planes, IGit git, IGitHub github, JobRunner jobs)
{
    /// <summary>The kind of the card a finished benchmark raises.</summary>
    public const string CardKind = "bench-result";

    /// <summary>The kind of the card naming the worktrees a finished benchmark could not remove.</summary>
    public const string LeftBehindKind = "bench-worktrees-left";

    /// <summary>The longest comment body posted: GitHub refuses a comment over 65536 characters.</summary>
    private const int MaxBody = 60000;

    // One at a time, so two benches queued together never pick the same worktree name.
    private static readonly Lock NameGate = new();

    /// <summary>One worktree of a bench after its removal: null <see cref="Why"/> when it is gone, else why it is still there.</summary>
    public sealed record WorktreeRemoval(string Worktree, string? Why);

    // The removals a caller awaits (WorktreesRemoved), by bench job id: completed in PostWhenEndedAsync's finally.
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyList<WorktreeRemoval>>> _removed = new(StringComparer.Ordinal);

    // The ids of the completed entries in `_removed`, oldest first: only the last KeptRemovals stay, so the map does not grow for the node's lifetime.
    private readonly ConcurrentQueue<string> _completed = new();
    private const int KeptRemovals = 64;

    /// <summary>
    /// Completes once the bench job <paramref name="jobId"/> has ended, its result is posted (or failed to be) and each of its worktrees is
    /// removed, with per worktree null (gone) or why it is still there (held and queued in the node's removal queue, or git's refusal).
    /// Also complete, with the same per worktree answers, when the post itself failed (a card says so); a worktree a bench left behind is named
    /// on a <see cref="LeftBehindKind"/> card as well. A job this run did not queue, or one whose entry is older than the last
    /// <c>KeptRemovals</c> completed removals (the map keeps only those), gives an already completed empty list. A node restart forgets the map.
    /// </summary>
    public Task<IReadOnlyList<WorktreeRemoval>> WorktreesRemoved(string jobId) =>
        _removed.TryGetValue(jobId, out var done) ? done.Task : Task.FromResult<IReadOnlyList<WorktreeRemoval>>([]);

    /// <summary>What one ref of a benchmark is: its label in the log and on the card, the ref as given, its commit and its worktree.</summary>
    private sealed record Leg(string Label, string Ref, string Sha, string Worktree);

    /// <summary>The words of a bench command, parsed.</summary>
    private sealed record Spec(string Repo, string? Ref, string? Baseline, string? Candidate, string? Fetch, int? Pr, TimeSpan Timeout, string[] Command, bool Local = false);

    /// <summary>Queues the benchmark; its result's <c>Made</c> is the job's id. The post follows when the job ends.</summary>
    /// <param name="guard">Says why a line may not run in a folder at all (<see cref="NodeCommands"/>, the merge guard and the search rule), asked before anything is reviewed; null for a bench with no such rule.</param>
    public async Task<CommandResult> RunAsync(CommandRequest command, CancellationToken cancellationToken, ScriptGate? gate = null, Func<string, string, Task<string?>>? guard = null)
    {
        if (Parse(command.Args ?? []) is not { } spec)
        {
            return state.Complete(command, "bench takes <repo> (--ref <ref> | --baseline <ref> --candidate <ref>) [--fetch <command>] [--pr <n>] [--local] [--timeout <seconds>] -- <command>");
        }
        var hasRef = spec.Ref is not null;
        var hasPair = spec.Baseline is not null && spec.Candidate is not null;
        var hasHalf = (spec.Baseline is null) != (spec.Candidate is null);
        if (hasRef == hasPair || hasHalf || hasRef && (spec.Baseline is not null || spec.Candidate is not null))
        {
            return state.Complete(command, "bench takes one --ref, or a --baseline and a --candidate together, not both and not neither");
        }
        if (spec.Command.Length == 0)
        {
            return state.Complete(command, "bench needs the benchmark command, after --");
        }
        if (spec.Timeout > JobRunner.MaxTimeout)
        {
            return state.Complete(command, $"a job may run {JobRunner.MaxTimeout.TotalHours:0} hours at most");
        }
        var repo = repos.Repos().FirstOrDefault(r => string.Equals(r.Name, spec.Repo, StringComparison.OrdinalIgnoreCase) || string.Equals(r.Path, spec.Repo, StringComparison.OrdinalIgnoreCase));
        if (repo is null)
        {
            return state.Complete(command, $"there is no repo {spec.Repo} among the clones this node knows (pilot repos lists them)");
        }

        SessionRow? owner = null;
        if (command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal))
        {
            var id = command.Target[Verbs.SessionTargetPrefix.Length..];
            owner = state.Sessions().FirstOrDefault(s => s.Id == id);
            if (owner is null)
            {
                return state.Complete(command, $"There is no session {id} to wake with the result");
            }
        }
        else if (command.Target != Verbs.NodeTarget)
        {
            return state.Complete(command, $"bench takes a session to wake ({Verbs.SessionTargetPrefix}<id>) or the node, not {command.Target}");
        }

        var lines = new[] { spec.Fetch, ShellLine.Join(spec.Command, OperatingSystem.IsWindows()) }.OfType<string>().Where(h => h.Length > 0).ToList();
        foreach (var handed in lines)
        {
            if (guard is not null && await guard(handed, repo.Path) is { } why)
            {
                return state.Complete(command, why);
            }
        }

        // A session's bench command is reviewed as a job's line is (#224): the fetch step and the benchmark command it is handed, before any worktree is
        // made, with the repo as the folder. The person's own bench (no gate) skips it.
        if (gate is not null)
        {
            foreach (var handed in lines)
            {
                // The line as text, not the file it runs: a bench runs in worktrees at other commits, where a relative path is another file (#2128).
                var outcome = await gate.ForJobAsync(handed, repo.Path, command.Who, owner?.Id, cancellationToken, readFiles: false);
                if (!outcome.Runs)
                {
                    return state.Complete(command, outcome.Stopped);
                }
            }
        }

        // The repo is brought up to date, so a ref that is a branch of origin is read as it stands there.
        await git.RunAsync(["fetch", "--quiet", "origin"], repo.Path, cancellationToken);
        (string Label, string Ref)[] wanted;
        if (spec.Ref is { } named)
        {
            wanted = [("ref", named)];
        }
        else if (spec.Baseline is { } baseline && spec.Candidate is { } candidate)
        {
            wanted = [("baseline", baseline), ("candidate", candidate)];
        }
        else
        {
            return state.Complete(command, "bench takes a ref, or a baseline and a candidate to compare");
        }
        var shas = new List<(string Label, string Ref, string Sha)>();
        foreach (var (label, name) in wanted)
        {
            if (await ResolveAsync(repo.Path, name, cancellationToken) is not { } sha)
            {
                return state.Complete(command, $"{repo.Name} has no commit {name} (not as given, not as origin/{name})");
            }
            shas.Add((label, name, sha));
        }

        List<Leg> legs;
        try
        {
            legs = await MakeWorktreesAsync(repo.Path, shas, cancellationToken);
        }
        catch (FlightException ex)
        {
            return state.Complete(command, ex.Message);
        }

        var scripts = Path.Combine(options.DataFolder, "jobs");
        Directory.CreateDirectory(scripts);
        var script = Path.Combine(scripts, $"bench-{Guid.NewGuid():N}{(OperatingSystem.IsWindows() ? ".ps1" : ".sh")}");
        // ShellLine.Join, not JoinForJob: the Windows script is pwsh text that never runs Git Bash, so a bash-headed command is pwsh-quoted here (and a bare bash on PATH there is not Git Bash routed).
        File.WriteAllText(script, ScriptFor(legs, spec.Fetch, ShellLine.Join(spec.Command, OperatingSystem.IsWindows())), new UTF8Encoding(encoderShouldEmitUTF8Identifier: OperatingSystem.IsWindows()));
        var line = OperatingSystem.IsWindows()
            ? $"pwsh -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File {Quote(script)}"
            : $"sh {Quote(script)}";
        var timeout = spec.Timeout == TimeSpan.Zero ? JobRunner.DefaultTimeout : spec.Timeout;
        // What a spot VM needs to run it instead, if the settings send it there (#823): the commits it benchmarks and the words it runs.
        var plan = new CloudBenchPlan
        {
            RepoPath = repo.Path,
            Refs = [.. legs.Select(l => new CloudBenchRef(l.Label, l.Ref, l.Sha))],
            Fetch = spec.Fetch,
            Command = spec.Command,
        };
        var (jobId, ended) = jobs.QueueBench(line, legs[0].Worktree, timeout, owner, spec.Local, plan, command.Machine, command.Agent ? command.Who : null);
        _removed[jobId] = new TaskCompletionSource<IReadOnlyList<WorktreeRemoval>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = PostWhenEndedAsync(repo, legs, spec, jobId, ended, script);
        return state.Complete(command, null, made: jobId);
    }

    private async Task<string?> ResolveAsync(string repoPath, string name, CancellationToken cancellationToken)
    {
        foreach (var candidate in new[] { name, $"origin/{name}" })
        {
            var parsed = await git.RunAsync(["rev-parse", "--verify", "--quiet", $"{candidate}^{{commit}}"], repoPath, cancellationToken);
            if (parsed.Ok && parsed.Output.Trim() is { Length: > 0 } sha)
            {
                return sha;
            }
        }
        return null;
    }

    // The names are short on purpose: BenchmarkDotNet builds its project in a generated folder under the worktree, and Windows
    // refuses a path over 260 characters, which a plane's worktree name (flight/pil675 and its sibling folders) would eat.
    private async Task<List<Leg>> MakeWorktreesAsync(string repoPath, List<(string Label, string Ref, string Sha)> shas, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(repoPath, ".claude", "worktrees");
        Directory.CreateDirectory(folder);
        await git.RunAsync(["worktree", "prune"], repoPath, cancellationToken);
        var made = new List<Leg>();
        try
        {
            foreach (var (label, name, sha) in shas)
            {
                Leg leg;
                lock (NameGate)
                {
                    var n = 1;
                    while (Directory.Exists(Path.Combine(folder, $"b{n}")))
                    {
                        n++;
                    }
                    leg = new Leg(label, name, sha, Path.Combine(folder, $"b{n}"));
                    // Held until git makes it: the name is taken by its folder, so the next pick skips it.
                    Directory.CreateDirectory(leg.Worktree);
                }
                // git adds a worktree into an empty folder.
                var add = await git.RunAsync(["worktree", "add", "--detach", leg.Worktree, sha], repoPath, cancellationToken);
                if (!add.Ok)
                {
                    TryDelete(leg.Worktree);
                    throw new FlightException($"git could not make the worktree of {name} ({CommitRefs.Short(sha)}): {add.Why}");
                }
                made.Add(leg);
            }
        }
        catch
        {
            foreach (var leg in made)
            {
                await RemoveAsync(repoPath, leg.Worktree, "the bench was refused");
            }
            throw;
        }
        return made;
    }

    private async Task PostWhenEndedAsync(RepoInfo repo, List<Leg> legs, Spec spec, string jobId, Task<JobRow> ended, string script)
    {
        try
        {
            var job = await ended;
            var body = Body(repo, legs, job, JobRunner.CloudTmpOf(options.DataFolder, jobId));
            var note = "";
            if (spec.Pr is { } pr)
            {
                try
                {
                    await github.CommentIssueAsync(repo.Path, pr, body.Length > MaxBody ? body[..MaxBody] + "\n\n_(cut: the rest is on the card)_" : body, CancellationToken.None);
                }
                catch (Exception ex) when (ex is FlightException or IOException or System.ComponentModel.Win32Exception)
                {
                    note = $"\n\n_The comment on #{pr.ToString(CultureInfo.InvariantCulture)} was not posted: {ex.Message}_";
                }
            }
            var title = $"The {repo.Name} benchmark {(job.State == JobState.Succeeded ? "finished" : "ended badly")}";
            var refs = legs.Count == 1 ? legs[0].Ref : $"{legs[0].Ref} against {legs[1].Ref}";
            state.RaiseCard(CardBin.ForYou, CardKind, Verbs.RepoTarget(repo.Path), title, $"{refs} (job {jobId}).\n\n{body}{note}",
                [new CardChoice { Label = "Mark it read", Verb = Verbs.Dismiss, Target = "" }],
                summary: $"Read the tables of {refs}: the benchmark {(job.State == JobState.Succeeded ? "finished" : "ended badly")}; nothing else waits on you.");
        }
        catch (Exception ex)
        {
            state.RaiseCard(CardBin.ForYou, CardKind, Verbs.RepoTarget(repo.Path), $"The {repo.Name} benchmark ended; its result was not posted", $"Job {jobId}: {ex.Message.Split('\n')[0].Trim()}\n\n{ex}");
        }
        finally
        {
            // Each is said, never dropped: gone (null), held and queued, or refused; the ones left are named on a card.
            var results = new List<WorktreeRemoval>();
            foreach (var leg in legs)
            {
                results.Add(new WorktreeRemoval(leg.Worktree, await RemoveAsync(repo.Path, leg.Worktree, $"bench job {jobId}")));
            }
            if (results.Where(r => r.Why is not null).ToList() is { Count: > 0 } left)
            {
                state.RaiseCard(CardBin.Handled, LeftBehindKind, Verbs.RepoTarget(repo.Path), $"The {repo.Name} benchmark left {left.Count} worktree{(left.Count == 1 ? "" : "s")} behind",
                    $"Job {jobId}: " + string.Join("\n", left.Select(r => $"{r.Worktree}: {r.Why}")) + "\n\nThe node's removal queue tries again at its next start.");
            }
            // The results a VM's bench copied back: on the card now.
            TryDelete(JobRunner.CloudTmpOf(options.DataFolder, jobId));
            try
            {
                File.Delete(script);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left in the node's jobs folder: harmless.
            }
            if (_removed.TryGetValue(jobId, out var done))
            {
                done.TrySetResult(results);
                _completed.Enqueue(jobId);
                while (_completed.Count > KeptRemovals && _completed.TryDequeue(out var old))
                {
                    _removed.TryRemove(old, out _);
                }
            }
        }
    }

    /// <summary>Removes a bench worktree; null when it is gone, else why it is still there. A held one goes in the node's removal queue.</summary>
    private async Task<string?> RemoveAsync(string repoPath, string worktree, string owner)
    {
        try
        {
            var held = await planes.RemoveAsync(repoPath, worktree, CancellationToken.None, force: true);
            if (held is not null)
            {
                planes.Queue?.Add(worktree, RemovalQueue.BenchKind, owner, held);
            }
            return held;
        }
        catch (Exception ex) when (ex is FlightException or IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    private static void TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The body's line for the bench job: how it ended, and the command that reads its output (#1730: not the log's path, outside a plane).</summary>
    internal static string JobLine(JobRow job) =>
        $"Job {job.Id} " + (job.State == JobState.Succeeded ? "succeeded (exit 0)" : job.ExitCode is { } code ? $"failed (exit {code})" : $"ended: {job.Error ?? job.State.ToString().ToLowerInvariant()}")
        + $". {JobLog.ReadWith(job.Id, "its output")}.";

    /// <summary>The card and comment body: per ref a heading with the ref and its short commit and then its tables, after the job's exit and log.</summary>
    private static string Body(RepoInfo repo, List<Leg> legs, JobRow job, string cloudTmp)
    {
        var text = new StringBuilder();
        text.Append("# Benchmark of ").AppendLine(repo.Name);
        text.AppendLine();
        text.AppendLine(JobLine(job));
        if (WhereItRan(job) is { } where)
        {
            text.AppendLine().AppendLine(where);
        }
        // On a VM the results were copied back to the job's folder, one per ref; on this machine they are in the ref's worktree.
        var onVm = job.BenchVm?.Size is not null;
        foreach (var leg in legs)
        {
            text.AppendLine().Append("## ").Append(leg.Label).Append(" `").Append(leg.Ref).Append("` at `").Append(CommitRefs.Short(leg.Sha)).AppendLine("`");
            var tables = Tables(onVm ? AzureBench.ResultsFolderOf(cloudTmp, leg.Label) : leg.Worktree);
            if (tables.Count == 0)
            {
                text.AppendLine().AppendLine("No BenchmarkDotNet results were found (no `*-report-github.md` under `BenchmarkDotNet.Artifacts/results`): see the log.");
                continue;
            }
            foreach (var (name, table) in tables)
            {
                text.AppendLine().Append("### ").AppendLine(name).AppendLine().AppendLine(table.Trim());
            }
        }
        return text.ToString();
    }

    /// <summary>
    /// The line of the card that says where the bench ran: the VM's size, image and region with its minutes and cost, and a spot eviction that
    /// made it start again; or, for a bench kept on this machine, why. Null for a row that has neither.
    /// </summary>
    internal static string? WhereItRan(JobRow job)
    {
        if (job.BenchVm is not { } vm)
        {
            return null;
        }
        if (vm.Size is null)
        {
            return vm.LocalBecause is { Length: > 0 } because ? $"Ran on this node's machine: {because}." : null;
        }
        var line = new StringBuilder($"Ran on a spot VM: `{vm.Size}`, image `{vm.Image}`, region `{vm.Region}`");
        if (vm.Minutes is { } minutes)
        {
            line.Append(CultureInfo.InvariantCulture, $", {minutes:0.#} minutes");
        }
        if (vm.Cost is { } cost)
        {
            line.Append(vm.PriceIsUpperBound ? ", at most " : ", costing ").Append(CultureInfo.InvariantCulture, $"${cost:0.00##}");
            if (vm.PricePerHour is { } price)
            {
                line.Append(CultureInfo.InvariantCulture, $" at ${price:0.0###} an hour");
            }
            if (vm.PriceIsUpperBound)
            {
                line.Append(" (the spot price could not be read, so the settings' most is counted)");
            }
        }
        line.Append('.');
        if (vm.Evictions > 0)
        {
            line.Append(vm.Evictions == 1
                ? " Azure evicted the spot VM once and the bench was re-queued on a new one."
                : $" Azure evicted the spot VM {vm.Evictions} times; the bench was re-queued once and ended when it was evicted again.");
        }
        // Resources a failed delete left behind cost money until a person deletes them: the row says which.
        if (job.State == JobState.Succeeded && job.Error is { Length: > 0 } left)
        {
            line.Append(" **").Append(left).Append("**");
        }
        return line.ToString();
    }

    private static List<(string Name, string Table)> Tables(string worktree)
    {
        var found = new List<string>();
        try
        {
            var results = Path.Combine(worktree, "BenchmarkDotNet.Artifacts", "results");
            if (Directory.Exists(results))
            {
                found.AddRange(Directory.EnumerateFiles(results, "*-report-github.md"));
            }
            if (found.Count == 0)
            {
                // A command that ran from a project folder leaves its artifacts there.
                foreach (var dir in Directory.EnumerateDirectories(worktree, "BenchmarkDotNet.Artifacts", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                {
                    if (!dir.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && Directory.Exists(Path.Combine(dir, "results")))
                    {
                        found.AddRange(Directory.EnumerateFiles(Path.Combine(dir, "results"), "*-report-github.md"));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
        var tables = new List<(string, string)>();
        foreach (var file in found.OrderBy(f => f, StringComparer.Ordinal))
        {
            try
            {
                var name = Path.GetFileName(file);
                tables.Add((name[..^"-report-github.md".Length], File.ReadAllText(file)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return tables;
    }

    // Per ref, in order: a marker line, the fetch step, then the command. A ref that fails does not skip the next, and the job exits
    // non-zero when any did.
    private static string ScriptFor(List<Leg> legs, string? fetch, string command)
    {
        var text = new StringBuilder();
        if (OperatingSystem.IsWindows())
        {
            text.AppendLine("$bad = 0");
            foreach (var leg in legs)
            {
                text.AppendLine($"Write-Output {PwshQuote(BenchMarkers.Start(leg.Label, leg.Ref, leg.Sha))}");
                text.AppendLine($"Set-Location -LiteralPath {PwshQuote(leg.Worktree)}");
                text.AppendLine("$global:LASTEXITCODE = 0");
                if (fetch is { Length: > 0 })
                {
                    text.AppendLine(fetch);
                    text.AppendLine("$fetched = $? -and -not $LASTEXITCODE");
                    text.AppendLine("$global:LASTEXITCODE = 0");
                }
                else
                {
                    text.AppendLine("$fetched = $true");
                }
                text.AppendLine("if ($fetched) {");
                text.AppendLine(command);
                text.AppendLine("if (-not $? -or $LASTEXITCODE) { $bad = if ($LASTEXITCODE) { $LASTEXITCODE } else { 1 } }");
                text.AppendLine($"}} else {{ Write-Output {PwshQuote(BenchMarkers.FetchFailed)}; $bad = 1 }}");
            }
            text.AppendLine("exit $bad");
        }
        else
        {
            text.AppendLine("bad=0");
            foreach (var leg in legs)
            {
                text.AppendLine($"echo {ShQuote(BenchMarkers.Start(leg.Label, leg.Ref, leg.Sha))}");
                text.AppendLine($"cd {ShQuote(leg.Worktree)} || bad=1");
                text.AppendLine("if {");
                text.AppendLine(fetch is { Length: > 0 } ? fetch : "true");
                text.AppendLine("}; then");
                // A subshell, so an exit in the command ends that ref only.
                text.AppendLine("(");
                text.AppendLine(command);
                text.AppendLine(")");
                text.AppendLine("code=$?; [ $code -ne 0 ] && bad=$code");
                text.AppendLine($"else echo {ShQuote(BenchMarkers.FetchFailed)}; bad=1; fi");
            }
            text.AppendLine("exit $bad");
        }
        return text.ToString();
    }

    private static string Quote(string path) => OperatingSystem.IsWindows() ? PwshQuote(path) : ShQuote(path);

    private static string PwshQuote(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string ShQuote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    // bench <repo> --ref r | --baseline b --candidate c [--fetch cmd] [--pr n] [--local] [--timeout seconds] -- command…; null when it does not read.
    // --local is the one flag that takes no value: the bench stays on this machine.
    private static Spec? Parse(string[] args)
    {
        if (args.Length == 0)
        {
            return null;
        }
        string? @ref = null, baseline = null, candidate = null, fetch = null;
        int? pr = null;
        var seconds = 0L;
        var local = false;
        var i = 1;
        for (; i < args.Length && args[i] != "--"; i++)
        {
            if (args[i] == Verbs.LocalArg)
            {
                local = true;
                continue;
            }
            if (i + 1 >= args.Length || args[i] is not ("--ref" or "--baseline" or "--candidate" or "--fetch" or "--pr" or "--timeout"))
            {
                return null;
            }
            var value = args[i + 1];
            switch (args[i])
            {
                case "--ref": @ref = value; break;
                case "--baseline": baseline = value; break;
                case "--candidate": candidate = value; break;
                case "--fetch": fetch = value; break;
                case "--pr":
                    if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                    {
                        return null;
                    }
                    pr = number;
                    break;
                default:
                    if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
                    {
                        return null;
                    }
                    break;
            }
            i++;
        }
        return new Spec(args[0], @ref, baseline, candidate, fetch, pr, TimeSpan.FromSeconds(seconds), i < args.Length ? [.. args.Skip(i + 1)] : [], local);
    }
}
