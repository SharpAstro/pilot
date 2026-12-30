using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// <c>setup-repo repo/&lt;path, name or owner/name&gt;</c>: gets one repo and this machine ready for pilot, each item on its own so one failure
/// never stops the rest, and answers one <see cref="RepoSetupOutcome"/> line per item. The repo half is its labels, the Priority field (both
/// <see cref="RepoSetup.RunAsync"/>, the same code a flight's create runs), the Ideas milestone and a starter <c>PILOT.md</c>. The machine half
/// reads the hooks, merge-guard, claude-permissions and mcp setup checks and fixes the ones that are not right. It always looks afresh, never
/// at what a flight's create did before. One runs at a time.
/// </summary>
public sealed class RepoSetupCommand(NodeState state, Planes planes, RepoCatalog catalog, RepoWatch watch, IGitHub github, NodeSetup setup)
{
    /// <summary>The setup checks the machine half reads, each on its own, and fixes when it is not ok.</summary>
    internal static readonly string[] MachineChecks = [NodeSetup.HooksKey, NodeSetup.MergeGuardKey, NodeSetup.ClaudePermissionsKey, NodeSetup.McpKey];

    /// <summary>Runs the setup checks again so the Settings page's cache shows the fixes (the node gives the live one); nothing by default.</summary>
    public Func<CancellationToken, Task> RefreshChecks { get; init; } = _ => Task.CompletedTask;

    private readonly SemaphoreSlim _one = new(1, 1);

    public async Task<CommandResult> RunAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        if (!command.Target.StartsWith(Verbs.RepoTargetPrefix, StringComparison.Ordinal) || command.Target.Length == Verbs.RepoTargetPrefix.Length)
        {
            return state.Complete(command, $"{Verbs.SetupRepo} takes a repo target, {Verbs.RepoTargetPrefix}<path, name or owner/name>, not {command.Target}");
        }
        await _one.WaitAsync(cancellationToken);
        try
        {
            var given = command.Target[Verbs.RepoTargetPrefix.Length..];
            var (main, refusal) = await ResolveAsync(given, cancellationToken);
            if (main is null)
            {
                return state.Complete(command, refusal);
            }
            var outcomes = await SetUpAsync(main, cancellationToken);
            return state.Complete(command, null, made: string.Join('\n', outcomes.Select(o => o.Line())));
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>The main checkout the target names, or why it names none. A rooted path resolves through the checkout it is in; anything else is a name the catalog knows.</summary>
    private async Task<(string? Main, string? Refusal)> ResolveAsync(string given, CancellationToken cancellationToken)
    {
        if (Path.IsPathRooted(given))
        {
            return await planes.MainCheckoutAsync(given, cancellationToken) is { } main
                ? (main, null)
                : (null, $"{given} is not inside a git repository; to set up a repo by name run: pilot repos setup <repo>");
        }
        var repos = catalog.Repos();
        var wanted = given.Trim();
        var found = repos.FirstOrDefault(r => string.Equals(r.Name, wanted, StringComparison.OrdinalIgnoreCase)
            || r.GitHub is { } gitHub && string.Equals(gitHub, wanted, StringComparison.OrdinalIgnoreCase));
        return found is null
            ? (null, $"{wanted} is not a repo the node knows; the known repos are {(repos.Length == 0 ? "none" : string.Join(", ", repos.Select(r => r.Name)))}")
            : (found.Path, null);
    }

    private async Task<List<RepoSetupOutcome>> SetUpAsync(string main, CancellationToken cancellationToken)
    {
        List<RepoSetupOutcome> outcomes = [];

        outcomes.Add(RepoRootItem(main));

        // The repo half on GitHub: the labels, the Priority field and the Ideas milestone. A repo with no GitHub origin has none of them.
        if (RepoCatalog.GitHubOf(Path.Combine(main, ".git")) is null)
        {
            const string Why = "the repo has no GitHub origin, so it has no labels, issue fields or milestones to make";
            outcomes.Add(new RepoSetupOutcome { Item = RepoSetup.FieldItem, Status = RepoSetupStatus.Skipped, Detail = Why });
            outcomes.Add(new RepoSetupOutcome { Item = "labels", Status = RepoSetupStatus.Skipped, Detail = Why });
            outcomes.Add(new RepoSetupOutcome { Item = IdeasItem, Status = RepoSetupStatus.Skipped, Detail = Why });
        }
        else
        {
            try
            {
                outcomes.AddRange((await RepoSetup.RunAsync(new GitHubTracker(github), main, stopAtRefusedLabel: false, cancellationToken)).Select(s => s.Outcome));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                outcomes.Add(new RepoSetupOutcome { Item = "labels", Status = RepoSetupStatus.Failed, Detail = $"GitHub could not be read: {ex.Message}" });
            }
            outcomes.Add(await IdeasMilestoneItemAsync(main, cancellationToken));
        }

        outcomes.Add(await PilotMdItemAsync(main, cancellationToken));

        foreach (var key in MachineChecks)
        {
            outcomes.Add(await MachineItemAsync(key, cancellationToken));
        }
        try
        {
            await RefreshChecks(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outcomes.Add(new RepoSetupOutcome { Item = "setup checks", Status = RepoSetupStatus.Skipped, Detail = $"the Settings page's checks were not read again: {ex.Message}" });
        }

        // So the repo shows as tracked at once, with the PILOT.md it now has. A read already running is joined, and one that passed this repo before
        // PILOT.md was written still says HasPilotMd false; that narrow race is accepted, since the next pass corrects it.
        try
        {
            await watch.RefreshAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outcomes.Add(new RepoSetupOutcome { Item = "repo watch", Status = RepoSetupStatus.Skipped, Detail = $"the repos were not read again: {ex.Message}" });
        }
        return outcomes;
    }

    private static string IdeasItem => $"milestone {IdeaIds.Milestone}";

    private RepoSetupOutcome RepoRootItem(string main)
    {
        const string Item = "repo root";
        var listed = catalog.Repos().Any(r => SamePath(r.Path, main) || SamePath(r.Path, RepoCatalog.RealFolder(main)));
        if (listed)
        {
            return new RepoSetupOutcome { Item = Item, Status = RepoSetupStatus.Present, Detail = $"the node lists {main}" };
        }
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(main)) ?? main;
        return new RepoSetupOutcome
        {
            Item = Item,
            Status = RepoSetupStatus.Skipped,
            Detail = $"{main} is under no repo root, so pilot does not list it; setup changes no setting. List its folder with: pilot settings set repo-roots <every root you use> {parent}",
        };
    }

    private async Task<RepoSetupOutcome> IdeasMilestoneItemAsync(string main, CancellationToken cancellationToken)
    {
        try
        {
            if ((await github.MilestonesAsync(main, cancellationToken)).Any(m => string.Equals(m.Title, IdeaIds.Milestone, StringComparison.OrdinalIgnoreCase)))
            {
                return new RepoSetupOutcome { Item = IdeasItem, Status = RepoSetupStatus.Present, Detail = "the repo has it" };
            }
            await github.IdeasMilestoneAsync(main, cancellationToken);
            return new RepoSetupOutcome { Item = IdeasItem, Status = RepoSetupStatus.Made, Detail = "made in the repo" };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RepoSetupOutcome { Item = IdeasItem, Status = RepoSetupStatus.Failed, Detail = ex.Message };
        }
    }

    internal const string PilotMdItem = "PILOT.md";

    private async Task<RepoSetupOutcome> PilotMdItemAsync(string main, CancellationToken cancellationToken)
    {
        var file = Path.Combine(main, RepoCatalog.MarkerFile);
        try
        {
            if (File.Exists(file))
            {
                return new RepoSetupOutcome { Item = PilotMdItem, Status = RepoSetupStatus.Present, Detail = "the checkout has it; the repo flies once it is on the default branch" };
            }
            if (await planes.DefaultRefAsync(main, cancellationToken) is { } defaultRef
                && (await planes.Git.RunAsync(["cat-file", "-e", $"{defaultRef}:{RepoCatalog.MarkerFile}"], main, cancellationToken)).Ok)
            {
                return new RepoSetupOutcome { Item = PilotMdItem, Status = RepoSetupStatus.Present, Detail = $"{defaultRef} has it and this checkout is behind: pilot repos sync takes it" };
            }
            // Never over a file: CreateNew refuses one that appeared since the look above.
            await using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(Starter), cancellationToken);
            }
            return new RepoSetupOutcome
            {
                Item = PilotMdItem,
                Status = RepoSetupStatus.Made,
                Detail = $"wrote a starter to {file}, not committed: fill in its TODO lines and commit it through a PR; the repo flies once the file is on the default branch, briefs quote it only from the default branch, and pilot repos sync leaves this checkout alone until then",
            };
        }
        catch (IOException) when (File.Exists(file))
        {
            return new RepoSetupOutcome { Item = PilotMdItem, Status = RepoSetupStatus.Present, Detail = "the checkout has it; the repo flies once it is on the default branch" };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Git failing to start (Win32Exception) is this item's failure, as every other item's is, not the whole command's.
            return new RepoSetupOutcome { Item = PilotMdItem, Status = RepoSetupStatus.Failed, Detail = $"{file}: {ex.Message}" };
        }
    }

    private Task<RepoSetupOutcome> MachineItemAsync(string key, CancellationToken cancellationToken) =>
        Task.Run(async () =>
        {
            var item = $"check {key}";
            try
            {
                if (setup.Check(key) is not { } check)
                {
                    return new RepoSetupOutcome { Item = item, Status = RepoSetupStatus.Failed, Detail = $"setup has no read of the check {key}" };
                }
                if (check.Ok)
                {
                    return new RepoSetupOutcome { Item = item, Status = RepoSetupStatus.Present, Detail = check.Title };
                }
                var error = await setup.FixAsync(key, cancellationToken);
                if (error is not null)
                {
                    return new RepoSetupOutcome { Item = item, Status = RepoSetupStatus.Failed, Detail = error };
                }
                // The fix says done; the check reads again so a fix that left it wrong is not reported as made.
                return setup.Check(key) is { Ok: true }
                    ? new RepoSetupOutcome { Item = item, Status = RepoSetupStatus.Made, Detail = $"{check.Title}: fixed" }
                    : new RepoSetupOutcome { Item = item, Status = RepoSetupStatus.Failed, Detail = $"{check.Title}: the fix ran but the check is still not ok" };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new RepoSetupOutcome { Item = item, Status = RepoSetupStatus.Failed, Detail = ex.Message };
            }
        }, cancellationToken);

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>The page written for a repo with none: short, true for any repo, with the owner's lines marked TODO.</summary>
    internal const string Starter = """
        # PILOT.md

        What a plane can and cannot do in this repo. The node quotes this page whole into the planner, worker and
        reviewer briefs, so keep it short. The lines marked TODO are the owner's to fill in.

        ## What a plane can and cannot do

        - A plane is a git worktree at `<repo>/.claude/worktrees/<code>` on `flight/<code>`. Work and commit only there.
          Do not push, open a PR or merge; the controller lands the flight. Leave nothing uncommitted in the plane, and
          put scratch output outside it.
        - Work that belongs to another repo is recorded with `pilot follow-up <owner/name> --title ...`, never with
          `gh issue create`.

        ## How a flight merges

        - TODO: how a PR lands here (a merge queue, who merges, squash or merge commit).
        - Take the base by a merge (`git fetch origin`, then `git merge origin/<default branch>`), never by a rebase,
          and never push with `--force`.

        ## Build and check

        - TODO: the build command, and the folder to run it in.
        - TODO: the test command a leg's check runs, and how to run one test class.
        - TODO: anything a plane cannot do here (a service it cannot start, a secret it cannot read).
        """ + "\n";
}
