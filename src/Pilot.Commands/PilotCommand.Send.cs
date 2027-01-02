using System.CommandLine;
using System.Globalization;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

public static partial class PilotCommand
{
    /// <summary>The --repo description of every command that reads <see cref="RepoPath(NodeClient, string?, string)"/>; it is the MCP schema's text too.</summary>
    internal const string RepoOptionDescription = "The repo, by its name or owner/name as pilot repos lists it (the node finds the checkout), or by the path of its checkout (any of its worktrees); else this folder. On another node (a node argument or --node) it is required: a name, or that machine's checkout path";

    /// <summary>
    /// The repo a flight is created on, as the node will read it. A value that is not rooted and names no folder from
    /// <paramref name="cwd"/> is a repo's name or owner/name, sent as given for the node to find among its own repos
    /// (a session outside every repo, the watchtower, has no checkout to resolve against). Otherwise, on this machine's node,
    /// the folder resolved here (this folder when none is named). On a node on the LAN a path is that machine's, sent as given
    /// and never resolved against this one (a Windows client turned a Linux node's /home/… into C:\home\…), and it must be named.
    /// </summary>
    internal static string RepoPath(NodeClient client, string? named, string cwd) => RepoPath(client, named, cwd, Directory.Exists);

    /// <summary><see cref="RepoPath(NodeClient, string?, string)"/> with the folder test given, so a test needs no disk.</summary>
    internal static string RepoPath(NodeClient client, string? named, string cwd, Func<string, bool> folderExists) => client.IsRemote
        ? named ?? throw new UsageException($"--repo is needed on a node on the LAN ({client.SocketPath}): a repo's name, or that machine's checkout path, not one of this machine's. Find them with `pilot repos --node {client.SocketPath}` (from MCP, the repos tool with node set to {client.SocketPath})")
        : named?.Trim() is { Length: > 0 } given && IsRepoName(given, folderExists, cwd) ? given : Path.GetFullPath(named ?? cwd, cwd);

    /// <summary>True for a value that is not rooted and names no existing folder (by <paramref name="folderExists"/>) from <paramref name="cwd"/>: a repo's name for the node to resolve.</summary>
    internal static bool IsRepoName(string given, Func<string, bool> folderExists, string cwd) =>
        !Path.IsPathRooted(given) && !folderExists(Path.GetFullPath(given, cwd));

    /// <summary>
    /// Who a command is from when nothing nearer says: the Claude session running this CLI, by its name on the node
    /// (Claude Code gives a session's tools <c>CLAUDE_CODE_SESSION_ID</c>), so the watchtower's commands are the
    /// watchtower's; else <paramref name="fallback"/>, the CLI for a person at a terminal or an MCP client by its name.
    /// </summary>
    internal static string Caller(SnapshotEvent snapshot, string? sessionId, string fallback = "cli") =>
        SessionNamed(snapshot, sessionId) ?? fallback;

    /// <summary>A session's name on the node by its Claude session id (<see cref="OwnRow"/>).</summary>
    private static string? SessionNamed(SnapshotEvent snapshot, string? sessionId) => OwnRow(snapshot, sessionId)?.Name;

    /// <summary>
    /// The row of the Claude session running this command, by the id Claude Code gives its tools (<c>CLAUDE_CODE_SESSION_ID</c>):
    /// the row whose current id it is, else the newest row that had it before a resume moved it to a new one
    /// (<see cref="SessionRow.EarlierSessionIds"/>). A resume can take a new id while the process runs on under the old one, so the
    /// session's own commands still carry it (pilot #1996: CON154's worker made its <c>pilot run</c> job "for a terminal", and its end
    /// was never told). Null for none, as from a terminal.
    /// </summary>
    internal static SessionRow? OwnRow(SnapshotEvent snapshot, string? sessionId)
    {
        if (sessionId is not { Length: > 0 } id)
        {
            return null;
        }
        return snapshot.Sessions.FirstOrDefault(s => string.Equals(s.SessionId, id, StringComparison.OrdinalIgnoreCase))
            ?? snapshot.Sessions.Where(s => s.EarlierSessionIds is { } earlier && earlier.Any(e => string.Equals(e, id, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(s => s.StartedAt).FirstOrDefault();
    }

    /// <summary>
    /// Who a Claude session's command is from: its name on the node (<see cref="Caller"/>), and when the node knows no such
    /// session (not polled yet) but the command is agent-run inside a flight's plane, that plane's own session (its flying leg's
    /// worker, a validator waiting, the review's reviewer, else a planner or worker row of the flight, else the flight's planner
    /// by the name the node gives it, <c>&lt;machine&gt;-&lt;flight&gt;-plan</c>, as a new flight's planner has no row yet), since a session working
    /// in a plane is that flight's and must not be taken for an assistant. Otherwise <paramref name="fallback"/>.
    /// </summary>
    /// <param name="machine">The node's machine prefix (<c>DU1</c>), for a planner's name; null when not known.</param>
    internal static string Sender(SnapshotEvent snapshot, string? sessionId, string cwd, bool agent, string fallback = "cli", string? machine = null) =>
        SessionNamed(snapshot, sessionId) ?? (agent ? PlaneSession(snapshot, cwd, machine) : null) ?? fallback;

    /// <summary>The name of the session the plane (or PR review worktree) holding <paramref name="cwd"/> belongs to, or null outside every one or when none is named.</summary>
    internal static string? PlaneSession(SnapshotEvent snapshot, string cwd, string? machine = null)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd)) + Path.DirectorySeparatorChar;
        if (snapshot.Flights.FirstOrDefault(f => f.State != FlightState.Landed
            && folder.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(f.Worktree)) + Path.DirectorySeparatorChar, comparison)) is { } flight)
        {
            return snapshot.Legs.FirstOrDefault(l => l.Flight == flight.Code && l.State == LegState.Flying)?.Worker
                ?? snapshot.Legs.FirstOrDefault(l => l.Flight == flight.Code && l.State == LegState.Planned && l.Validation == LegValidation.Pending)?.Validator
                ?? (flight.Review is { State: ReviewState.Reviewing } review ? review.Reviewer : null)
                ?? snapshot.Sessions.FirstOrDefault(s => s.Flight == flight.Code && s.Role is SessionRole.Planner or SessionRole.Worker or SessionRole.Reviewer)?.Name
                ?? (machine is { Length: > 0 } ? $"{machine.ToLowerInvariant()}-{flight.Code.ToLowerInvariant()}-plan" : null);
        }
        return PrHere(snapshot, cwd) is { Who: not "cli" } pr ? pr.Who : null;
    }

    /// <summary>
    /// Who a command is from: the Claude session running this host by its name on the node, where there is one, else
    /// <paramref name="who"/>. Sent to another node (<c>--node</c>), the session is looked up on this machine's node
    /// (<paramref name="hereSocket"/>), which runs it: the target's snapshot does not have it, and a watchtower's tell went
    /// as <c>cli</c>, unmarked, as if the person had written it.
    /// </summary>
    private static async Task<string> SenderAsync(NodeClient client, string? hereSocket, string who, bool bySession, bool agent, string cwd, string? sessionId, CancellationToken cancellationToken)
    {
        if (!bySession || (sessionId is not { Length: > 0 } && !agent))
        {
            return who;
        }
        if (client.IsRemote && sessionId is { Length: > 0 } && await NamedHereAsync(hereSocket, sessionId, cancellationToken) is { } here)
        {
            return here;
        }
        return Sender(await SnapshotAsync(client, cancellationToken), sessionId, cwd, agent, who, agent ? await MachineAsync(client, cancellationToken) : null);
    }

    /// <summary>The name this machine's node gives the Claude session <paramref name="sessionId"/>, or null when it has none or no node answers here.</summary>
    private static async Task<string?> NamedHereAsync(string? hereSocket, string sessionId, CancellationToken cancellationToken)
    {
        try
        {
            using var here = new NodeClient(NodeSocket.Resolve(hereSocket));
            return SessionNamed(await SnapshotAsync(here, cancellationToken), sessionId);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Net.Sockets.SocketException or IOException or System.Net.WebSockets.WebSocketException)
        {
            return null;
        }
    }

    /// <summary>The node's machine prefix, or null when it cannot be had: the name of a planner the node has not listed yet is built from it.</summary>
    private static async Task<string?> MachineAsync(NodeClient client, CancellationToken cancellationToken)
    {
        try
        {
            return (await client.GetNodeAsync(cancellationToken)).MachinePrefix is { Length: > 0 } prefix ? prefix : null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    private static string NewRequestId() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// The node's answer to a command, or <see cref="CommandTimeoutException"/> once it has not answered in <paramref name="deadline"/>:
    /// the client itself waits without limit, as a command may run for minutes, so the CLI sets its own, and says so.
    /// </summary>
    private static async Task<ResponseEnvelope<CommandResult>> SendCommandAsync(NodeClient client, CommandRequest request, TimeSpan deadline, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(deadline);
        try
        {
            return await client.SendAsync(request, budget.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested)
        {
            throw new CommandTimeoutException(deadline);
        }
    }

    private static async Task<int> SendAsync(NodeClient client, string? hereSocket, string verb, string target, string[] args, string who, bool bySession, bool agent, string? why, string cwd, string? sessionId, TextWriter output, string requestId, TimeSpan deadline, CancellationToken cancellationToken, string? attachment = null, string? settledBy = null)
    {
        who = await SenderAsync(client, hereSocket, who, bySession, agent, cwd, sessionId, cancellationToken);
        var envelope = await SendCommandAsync(client, new CommandRequest { Verb = verb, Target = target, Args = args, Who = who, Agent = agent, Why = why, RequestId = requestId, SessionId = verb == Verbs.ReportState ? sessionId : null, Attachment = attachment, SettledBy = settledBy }, deadline, cancellationToken);
        if (envelope.Success && envelope.Response is { Ok: true, Waiting: { Length: > 0 } waiting })
        {
            // Queued behind a lock the node's other work holds: not done, and not to be sent again, as it runs once the lock frees.
            // A finish's own words say what runs and what its worker does (end its turn); the generic tail would send it to look. One that waits for the person's approval says where and until when.
            await output.WriteLineAsync(verb == Verbs.FinishLeg || envelope.Response.Way == RemoteOpen.WaitsForApproval
                ? $"queued: {verb} {target}: {waiting}"
                : $"queued: {verb} {target}: {waiting}; it runs when that is done, and its outcome comes on the event stream and a Handled card (pilot status)");
            return ExitQueued;
        }
        if (envelope.Success && envelope.Response is { Ok: true } result)
        {
            await output.WriteLineAsync($"ok: {verb} {target}{(result.Way is { } way ? $" ({way})" : "")}");
            if (verb is Verbs.Say or Verbs.Tell && result.Made is { Length: > 0 } redirected)
            {
                await output.WriteLineAsync($"note: {redirected}");
            }
            if (verb == Verbs.Answer && CardAnswering.IsJoined(result.Made))
            {
                // A press that joined an answer already taken (#792): said, so the caller can tell it from a fresh run, as the GUI and TUI log it.
                await output.WriteLineAsync($"joined: {result.Made}");
            }
            if (verb == Verbs.SyncRepos)
            {
                foreach (var outcome in RepoSyncOutcome.Parse(result.Made))
                {
                    await output.WriteLineAsync($"{outcome.Name}  {outcome.Status}  {outcome.Detail}");
                }
            }
            if (verb == Verbs.SetupRepo)
            {
                var items = RepoSetupOutcome.Parse(result.Made);
                foreach (var item in items)
                {
                    await output.WriteLineAsync($"{item.Item}  {item.Status}  {item.Detail}");
                }
                if (items.Any(i => i.Status == RepoSetupStatus.Failed))
                {
                    await output.WriteLineAsync($"setup of {target[Verbs.RepoTargetPrefix.Length..]} did not finish: the failed items above need a look; the rest is done");
                    return 1;
                }
            }
            if (verb == Verbs.CreateIssue && result.Made is { Length: > 0 } issueNumber)
            {
                await output.WriteLineAsync($"created issue #{issueNumber}");
            }
            if (verb is Verbs.NoteIdea or Verbs.MoveIdea && result.Made is { Length: > 0 } ideaId)
            {
                // "<repo> I<n>" when filed or moved; when two repos fit, the card that asks which.
                await output.WriteLineAsync(result.Way == IdeaEditWays.Asked
                    ? $"asked: card {ideaId} offers the repos it fits (File in <repo>); nothing is filed until you choose"
                    : ideaId);
            }
            if (verb == Verbs.ProposeMilestone && result.Milestones is { } proposed)
            {
                await WriteMilestonesAsync(output, result.Made ?? target, proposed);
                await output.WriteLineAsync($"nothing is planned: pilot idea {result.Made ?? target} plan --milestone <name> (or --new-milestone <title> [--milestone-description <line>]) plans it");
            }
            if (verb == Verbs.CheckReady && result.Readiness is { } checkedReady)
            {
                await WriteReadinessAsync(output, result.Made ?? target, checkedReady);
            }
            if (verb == Verbs.Maintenance && result.Maintenance is { } maintained)
            {
                // --all and --out ride in the args; the node reads only --dry-run, and the list is printed and written here.
                foreach (var line in MaintenanceListing.Lines(maintained, args.Contains("--all")))
                {
                    await output.WriteLineAsync(line);
                }
                if (Array.IndexOf(args, "--out") is var at and >= 0 && at + 1 < args.Length)
                {
                    await File.WriteAllTextAsync(Path.GetFullPath(args[at + 1], cwd), MaintenanceListing.Tsv(maintained), cancellationToken);
                    await output.WriteLineAsync($"wrote {args[at + 1]}");
                }
            }
            if (verb == Verbs.SuggestMilestones && result.Suggestions is { } suggested)
            {
                await WriteSuggestionsAsync(output, suggested);
            }
            if (verb == Verbs.AcceptMilestones && result.Made is { Length: > 0 } accepted)
            {
                await output.WriteLineAsync($"moved: {accepted}");
            }
            if (verb == Verbs.DeclineMilestones && result.Made is { Length: > 0 } declined)
            {
                await output.WriteLineAsync($"declined: {declined}");
            }
            if (verb == Verbs.BreakUpIssue && result.BreakUp is { } broken)
            {
                BreakUpCache.Write(target, broken);
                await output.WriteLineAsync($"{result.Made ?? target}: proposed {broken.Parts.Length} parts");
                for (var i = 0; i < broken.Parts.Length; i++)
                {
                    var part = broken.Parts[i];
                    await output.WriteLineAsync($"{i + 1}. {part.Title}");
                    if (part.Body.Trim() is { Length: > 0 } partBody)
                    {
                        await output.WriteLineAsync("   " + partBody.Replace("\n", "\n   ", StringComparison.Ordinal));
                    }
                    foreach (var question in part.OpenQuestions)
                    {
                        await output.WriteLineAsync($"   ? {question}");
                    }
                }
                await output.WriteLineAsync("nothing is written: pilot issue break-up <issue> --save accepts it (part 1 replaces the issue, the rest are new issues), --discard drops it");
            }
            if (verb == Verbs.AcceptBreakUp && result.Made is { Length: > 0 } madeParts)
            {
                await output.WriteLineAsync($"broken up {target.Split('/')[^1]}: part 1 stays in it, new issues {madeParts}");
            }
            if (verb == Verbs.TidyIdea && result.Tidy is { } tidy)
            {
                var id = result.Made ?? target;
                if (tidy.Milestone is { } tidyMilestone)
                {
                    await WriteMilestonesAsync(output, id, tidyMilestone);
                }
                IdeaTidyCache.Write(target, tidy);
                if (IdeaDiff.Unified(IdeaTidyCache.Joined(tidy.CurrentTitle, tidy.CurrentBody), IdeaTidyCache.Joined(tidy.Title, tidy.Body), $"{id} (GitHub)", $"{id} (tidied)") is { Length: > 0 } diff)
                {
                    await output.WriteAsync(diff);
                    await output.WriteLineAsync($"nothing is saved: pilot idea {id} tidy --save writes it (through the same up-to-date check as an edit), pilot idea {id} tidy --discard drops it");
                }
                else
                {
                    IdeaTidyCache.Discard(target);
                    await output.WriteLineAsync($"{id} is tidy already: nothing to change");
                }
            }
            if (verb == Verbs.SaveTidyIdea && result.Made is { Length: > 0 } tidied)
            {
                if (result.Way == IdeaEditWays.Asked)
                {
                    await output.WriteLineAsync($"asked: the tidy and GitHub's contradict, nothing is saved until card {tidied} is answered");
                }
                else
                {
                    await output.WriteLineAsync($"{tidied} {result.Way}");
                }
            }
            if (verb == Verbs.EditIdea && result.Made is { Length: > 0 } edited)
            {
                if (result.Way == IdeaEditWays.Asked)
                {
                    await output.WriteLineAsync($"asked: your edit and GitHub's contradict, nothing is saved until card {edited} is answered");
                    if ((await SnapshotAsync(client, cancellationToken)).Cards.FirstOrDefault(c => c.Id == edited) is { } asked)
                    {
                        await output.WriteLineAsync($"{asked.Id}  {asked.Title}");
                        if (asked.Detail is { Length: > 0 } detail)
                        {
                            await output.WriteLineAsync(detail);
                        }
                        await output.WriteLineAsync($"choices: {string.Join(", ", asked.Choices.Select((c, i) => $"{i + 1} {c.Label}"))}");
                    }
                }
                else
                {
                    await output.WriteLineAsync($"{edited} {result.Way}");
                }
            }
            if (verb is Verbs.Overlap or Verbs.NothingToPlan or Verbs.Touches or Verbs.Separate or Verbs.ConnectOverlap or Verbs.Connect or Verbs.Disconnect or Verbs.WaitLeg or Verbs.Summarise or Verbs.ReviewCost or Verbs.Order or Verbs.OrderDone or Verbs.Orders or Verbs.Schedule or Verbs.ScheduleStop or Verbs.Schedules or Verbs.DesignNew or Verbs.DesignFromIdea or Verbs.DesignLink or Verbs.DesignUnlink or Verbs.DesignBrief or Verbs.DesignSay or Verbs.DesignDraft or Verbs.DesignCheck or Verbs.DesignRender or Verbs.DesignPublish or Verbs.DesignEdit or Verbs.DesignDiscard or Verbs.DesignIssue or Verbs.DesignBuild && result.Made is { Length: > 0 } told)
            {
                await output.WriteLineAsync(told);
            }
            if (verb == Verbs.CreateFlight && result.Output is { Length: > 0 } unread)
            {
                // What the node could not read of the flight's needs (#255): the flight is made, maybe on a node that lacks what it needs, and a card keeps this too.
                await output.WriteLineAsync($"note: {unread}");
            }
            if (verb == Verbs.CreateFlight && result.Way is { Length: > 0 } routed)
            {
                // Made on another node of the fleet, as this one is in maintenance: its code is not in this node's flights, so there is
                // no row to show here, only where it went.
                await output.WriteLineAsync(routed);
            }
            else if (verb is Verbs.CreateFlight or Verbs.PlanIdea or Verbs.OpenPr)
            {
                await output.WriteAsync(Status(await SnapshotAsync(client, cancellationToken), newestOnly: verb != Verbs.OpenPr, code: verb == Verbs.OpenPr ? target[Verbs.FlightTargetPrefix.Length..] : null));
            }
            return 0;
        }
        await output.WriteLineAsync($"refused: {verb} {target}: {envelope.Response?.Error ?? envelope.Error}");
        return 1;
    }

    /// <summary>
    /// The node's state as the in-play snapshot (PIL1723): the live sessions, the flights, the open and recently closed cards and the queued, running
    /// and recently ended jobs, which is all most commands read. <paramref name="history"/> is for a command that shows ended rows (cards --all, a
    /// job list, a status of a landed flight): it asks the node for the rest and reads the pages to the last, so the snapshot returned holds what the
    /// whole one did. A node older than wire 35 ignores the scope and sends the whole, and is read as before. <paramref name="historyIf"/> asks for it only when the in-play snapshot proves too little (a row it lacks). <paramref name="kind"/> is the client kind
    /// the node names in its log.
    /// </summary>
    internal static async Task<SnapshotEvent> SnapshotAsync(NodeClient client, CancellationToken cancellationToken, bool history = false, string kind = ClientKinds.Cli, Func<SnapshotEvent, bool>? historyIf = null)
    {
        await using var events = await client.OpenEventsAsync(since: null, stream: null, cancellationToken, scope: SnapshotScopes.InPlay, client: kind);
        var snapshot = await events.ReadAsync(cancellationToken) as SnapshotEvent
            ?? throw new IOException("the node's stream did not start with a snapshot");
        if (!(history || historyIf?.Invoke(snapshot) == true) || (await client.GetNodeAsync(cancellationToken)).WireVersion < 35)
        {
            return snapshot;
        }
        await events.AskHistoryAsync(cancellationToken);
        var sessions = snapshot.Sessions.ToDictionary(r => r.Id);
        var cards = snapshot.Cards.ToDictionary(r => r.Id);
        var jobs = snapshot.Jobs.ToDictionary(r => r.Id);
        // Deltas that arrive before the pages are skipped: the rows they carry are newer than the snapshot's, and a command reads one moment.
        while (await events.ReadAsync(cancellationToken) is { } next)
        {
            if (next is not SnapshotHistoryEvent page)
            {
                continue;
            }
            foreach (var row in page.Sessions)
            {
                sessions.TryAdd(row.Id, row);
            }
            foreach (var row in page.Cards)
            {
                cards.TryAdd(row.Id, row);
            }
            foreach (var row in page.Jobs)
            {
                jobs.TryAdd(row.Id, row);
            }
            if (page.Last)
            {
                break;
            }
        }
        return snapshot with { Sessions = [.. sessions.Values], Cards = [.. cards.Values], Jobs = [.. jobs.Values] };
    }
}
