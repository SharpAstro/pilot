using System.CommandLine;
using System.Globalization;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

public static partial class PilotCommand
{
    /// <summary>
    /// Each tracked repo (every repo with <paramref name="all"/>) a line, its worktrees and open PRs indented under it:
    /// <c>name  branch  clean|dirty (tracked files changed)  +ahead/-behind (the default branch)  flights</c>.
    /// </summary>
    internal static string Repos(IReadOnlyList<RepoStatus> rows, bool all, IReadOnlyList<FlightRow>? flights = null, TimeZoneInfo? zone = null, DateTimeOffset? now = null, ReposRow? read = null)
    {
        var text = new System.Text.StringBuilder();
        if (FailingLine(read, now ?? DateTimeOffset.UtcNow) is { } failing)
        {
            text.AppendLine(failing);
        }
        var shown = rows.Where(r => all || r.Tracked).ToList();
        foreach (var repo in shown)
        {
            if (repo.Unread)
            {
                text.AppendLine($"{repo.Name}  not read yet  {repo.Flights} {(repo.Flights == 1 ? "flight" : "flights")}{(repo.Tracked ? "" : "  untracked")}");
                foreach (var problem in repo.Errors)
                {
                    text.AppendLine($"    ! {problem}");
                }
                continue;
            }
            var sync = repo.Ahead is { } ahead && repo.Behind is { } behind
                ? $"  ahead {ahead}, behind {behind} of {repo.DefaultBranch}"
                : "";
            text.AppendLine($"{repo.Name}  {repo.Branch ?? "(detached)"}  {(repo.Dirty ? "dirty" : "clean")}{sync}  {repo.Flights} {(repo.Flights == 1 ? "flight" : "flights")}{(repo.Tracked ? "" : "  untracked")}");
            foreach (var tree in repo.Worktrees)
            {
                text.AppendLine($"    worktree {tree.Branch ?? "(detached)"}{(tree.Flight is { } f ? $"  {f}" : "")}  {(tree.Dirty ? "dirty" : "clean")}  {tree.Files} {(tree.Files == 1 ? "file" : "files")} +{tree.Added} -{tree.Removed}  {tree.Path}");
                if (DoingOf(flights, tree.Flight) is { } doing)
                {
                    text.AppendLine($"        {DoingText.Line(doing, zone, now)}");
                }
            }
            foreach (var pr in repo.PullRequests)
            {
                text.AppendLine($"    PR #{pr.Number} {pr.Title}  {pr.Head}{(pr.Flight is { } f ? $"  {f}" : "")}  {(pr.Draft ? "draft" : "ready")}{(pr.Checks is { } checks ? $"  checks {checks}" : "")}{(pr.Labels.Length > 0 ? $"  labels {string.Join(", ", pr.Labels)}" : "")}");
            }
            foreach (var problem in repo.Errors)
            {
                text.AppendLine($"    ! {problem}");
            }
        }
        // A read that failed with no row to show says nothing about which repos are tracked.
        if (shown.Count == 0 && !(rows.Count == 0 && read?.Failing is not null))
        {
            text.Append(all ? "No repos.\n" : "No tracked repos; --all lists every repo.\n");
        }
        return text.ToString();
    }

    /// <summary>What a repo read that keeps failing says first: the age of the last good read and why the reads since failed (#2090); null for a good read.</summary>
    internal static string? FailingLine(ReposRow? read, DateTimeOffset now) => read switch
    {
        { Failing: { } failing, ReadAt: { } at } => $"last read {PullRequestsRow.Age(at, now)} ({at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}Z); every read since has failed: {failing.Why}",
        { Failing: { } failing } => $"no good read yet; every read has failed: {failing.Why}",
        _ => null,
    };
    /// <summary>The doing line the node's snapshot holds for flight <paramref name="code"/>; null for none or a worktree with no flight.</summary>
    internal static FlightDoing? DoingOf(IReadOnlyList<FlightRow>? flights, string? code) =>
        code is null ? null : flights?.FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase))?.Doing;

    private sealed partial class BuildContext
    {
        /// <summary>Makes repos and prs: each tracked repo and every open PR, as the node last read them.</summary>
        internal (Command, Command, Command) RepoCommands()
        {
            // repos
            var allRepos = new Option<bool>("--all") { Description = "Repos nothing has flown in too, not only the tracked ones" };
            var freshRepos = new Option<bool>("--refresh") { Description = "Wait for a fresh read of git and gh, not the node's cache: every repo's git status is read again unless it was read within the last 5 s" };
            var reposCommand = Action(new Command("repos", "Each tracked repo: its branch, worktrees and open PRs, as the node last read them") { Options = { allRepos, freshRepos } },
                async (p, client, ct) =>
                {
                    var envelope = await client.GetRepoStatusAsync(ct, p.GetValue(freshRepos));
                    if (envelope is not { Success: true, Response: { } rows })
                    {
                        await error.WriteLineAsync($"pilot: {envelope.Error}");
                        return 1;
                    }
                    var everyRepo = p.GetValue(allRepos);
                    // A flight's doing line is the node's own read of the flight, so it comes from the snapshot, not from the repo read.
                    var snapshot = await SnapshotAsync(client, ct);
                    var flights = snapshot.Flights;
                    await WriteAsync(p.GetValue(outputFormat), () => Repos(rows, everyRepo, flights, read: snapshot.Repos), () => ReposMarkdown.Build(rows, everyRepo, flights, read: snapshot.Repos));
                    return 0;
                });

            var syncRepo = new Argument<string?>("repo") { Description = "Only this tracked repo (its name or path); every other main checkout is left as it is. All tracked repos when left out", Arity = ArgumentArity.ZeroOrOne };
            reposCommand.Subcommands.Add(Action(new Command("sync", "git fetch -p --all in each tracked repo (or only the one named), then fast-forward its default branch; a checkout with uncommitted changes to tracked files, off-branch or diverged is left alone and said so") { Arguments = { syncRepo } },
                (p, client, ct) => Send(client, Verbs.SyncRepos, Verbs.NodeTarget, p.GetValue(syncRepo) is { Length: > 0 } one ? [one] : [], who, ct)));

            // repos setup <repo>, and repo setup for the folder the command runs in: the same verb, setup-repo.
            var setupRepoArg = new Argument<string>("repo") { Description = "A repo the node knows: its name, owner/name or the path of its checkout (tracked or not)" };
            reposCommand.Subcommands.Add(Action(new Command("setup", "Get a repo the node knows (by name, owner/name or path) and this machine ready for pilot, and say what changed: the repo's labels, Priority field and Ideas milestone, a starter PILOT.md (never committed, never over a file), and the hooks, merge-guard, claude-permissions and mcp setup checks. A line per item: present, made, skipped or failed; exits 1 when one failed. This machine only") { Arguments = { setupRepoArg }, Options = { actingOn } },
                (p, client, ct) => Send(client, Verbs.SetupRepo, Verbs.RepoTarget(RepoGiven(p.GetRequiredValue(setupRepoArg))), [], who, ct, p.GetValue(actingOn))));

            var repoCommand = new Command("repo", "The repo of the folder this command runs in");
            repoCommand.Subcommands.Add(Action(new Command("setup", "Get the repo of the current folder (a subfolder or a plane means its main checkout) and this machine ready for pilot, and say what changed: the repo's labels, Priority field and Ideas milestone, a starter PILOT.md (never committed, never over a file), and the hooks, merge-guard, claude-permissions and mcp setup checks. A line per item: present, made, skipped or failed; exits 1 when one failed. Outside a git repo use: pilot repos setup <repo>. This machine only") { Options = { actingOn } },
                (p, client, ct) => Send(client, Verbs.SetupRepo, Verbs.RepoTarget(Path.GetFullPath(cwd)), [], who, ct, p.GetValue(actingOn))));

            // prs
            var needsMe = new Option<bool>("--needs-me") { Description = "Only the PRs that wait on you: ready, changes requested or conflicts" };
            var freshPrs = new Option<bool>("--refresh") { Description = "Ask the node to read GitHub now, not wait for its minute" };
            var watchPrs = new Option<bool>("--watch") { Description = "Stay on the node's event stream as a client showing the Pull requests page (the node reads every minute meanwhile), and print the PRs again each time they change; stop with Ctrl+C" };
            var prsCommand = Action(new Command("prs", "Every open PR of the repos pilot works in, grouped by repo, with GitHub's merge state, as the node last read them") { Options = { needsMe, freshPrs, watchPrs } },
                async (p, client, ct) =>
                {
                    if (p.GetValue(freshPrs))
                    {
                        var asked = (await client.SendAsync(new CommandRequest { Verb = Verbs.RefreshPullRequests, Target = Verbs.NodeTarget, Who = who }, ct)).Response;
                        if (asked is { Ok: false })
                        {
                            await error.WriteLineAsync($"pilot: {asked.Error}");
                            return 1;
                        }
                    }
                    var onlyMine = p.GetValue(needsMe);
                    string? thisNode = null;
                    try
                    {
                        var info = await client.GetNodeAsync(ct);
                        thisNode = info.MachinePrefix.Length > 0 ? info.MachinePrefix : info.MachineName;
                    }
                    catch (HttpRequestException)
                    {
                        // Without the node's name no repo is marked as a peer's.
                    }
                    async Task PrintAsync(PullRequestsRow? shown)
                    {
                        var now = DateTimeOffset.UtcNow;
                        await WriteAsync(p.GetValue(outputFormat), () => PullRequestsMarkdown.Plain(shown, onlyMine, now, thisNode), () => PullRequestsMarkdown.Build(shown, onlyMine, now, thisNode));
                    }
                    if (!p.GetValue(watchPrs))
                    {
                        await PrintAsync((await SnapshotAsync(client, ct)).PullRequests);
                        return 0;
                    }
                    // The stream stays open and says the page shown: the node counts this command as a viewer until it ends or the stream closes.
                    try
                    {
                        await using var events = await client.OpenEventsAsync(since: null, stream: null, ct, scope: SnapshotScopes.InPlay, client: ClientKinds.Cli);
                        if (await events.ReadAsync(ct) is not SnapshotEvent snapshot)
                        {
                            await error.WriteLineAsync("pilot: the node's stream did not start with a snapshot");
                            return 1;
                        }
                        await events.SayPageAsync(ClientPages.PullRequests, ct);
                        await PrintAsync(snapshot.PullRequests);
                        while (await events.ReadAsync(ct) is { } next)
                        {
                            if (next is PullRequestsChangedEvent changed)
                            {
                                await PrintAsync(changed.Row);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // Ctrl+C: the stream closing with this command is how the node forgets the page.
                    }
                    return 0;
                });

            return (reposCommand, prsCommand, repoCommand);
        }

        /// <summary>A repo given by name or owner/name goes as it is (so is a name with a leading dot, such as .github); a path (rooted, exactly . or .., or starting ./ ../ .\ ..\) is made full against the folder the command runs in.</summary>
        private string RepoGiven(string given) =>
            IsPath(given) ? Path.GetFullPath(given, cwd) : given.Trim();

        private static bool IsPath(string given) =>
            Path.IsPathRooted(given) || given is "." or ".."
            || given.StartsWith("./", StringComparison.Ordinal) || given.StartsWith("../", StringComparison.Ordinal)
            || given.StartsWith(".\\", StringComparison.Ordinal) || given.StartsWith("..\\", StringComparison.Ordinal);
    }
}
