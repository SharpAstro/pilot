using System.CommandLine;
using System.Globalization;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

public static partial class PilotCommand
{
    /// <summary>The flights not landed, and how many landed ones that leaves out.</summary>
    internal static (List<FlightRow> Flights, int Landed) InTheAir(List<FlightRow> flights) =>
        ([.. flights.Where(f => f.State != FlightState.Landed)], flights.Count(f => f.State == FlightState.Landed));

    internal static string LandedHidden(int landed, string command = "pilot status --all") =>
        $"{landed} landed {(landed == 1 ? "flight" : "flights")} not shown: {command}";

    /// <summary>How many archived flights <c>pilot status --archived</c> shows on a page.</summary>
    internal const int ArchivedPageSize = 20;

    private static string Date(DateTimeOffset when) => when.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>One page (<paramref name="number"/>, 1 based) of the archive's index: a line per flight, how many there are, and how to see the next page.</summary>
    internal static string ArchivedList(ArchivedFlightsPage page, int number, bool markdown)
    {
        var from = (number - 1) * ArchivedPageSize;
        var shownTo = from + page.Rows.Length;
        var noun = page.Total == 1 ? "flight" : "flights";
        var summary = page.Total == 0
            ? "No archived flights."
            : page.Rows.Length == 0
                ? $"{page.Total} archived {noun}; page {number} is past the end"
                : $"{page.Total} archived {noun}, {from + 1} to {shownTo}{(shownTo < page.Total ? $"; next page: pilot status --archived --page {number + 1}" : "")}";
        var text = new System.Text.StringBuilder();
        if (markdown)
        {
            text.AppendLine("# pilot status --archived").AppendLine().AppendLine(summary).AppendLine();
            if (page.Rows.Length > 0)
            {
                text.AppendLine("| Code | Title | PR | Landed |").AppendLine("| --- | --- | --- | --- |");
                foreach (var row in page.Rows)
                {
                    var pr = row.PullRequest is { } n ? (row.PullRequestUrl is { } url ? $"[#{n}]({url})" : $"#{n}") : "none";
                    text.AppendLine($"| {row.Code} | {Markdown.Text(row.Title ?? "")} | {pr} | {(row.LandedAt is { } at ? Date(at) : "not stamped")} |");
                }
            }
            return text.ToString();
        }
        foreach (var row in page.Rows)
        {
            text.AppendLine($"{row.Code}  {row.Title ?? "(no title)"}  ({row.Repo}, {(row.PullRequest is { } n ? $"PR #{n}" : "no PR")}, landed {(row.LandedAt is { } at ? Date(at) : "(not stamped)")})");
        }
        text.AppendLine(summary);
        return text.ToString();
    }

    /// <summary>The <c>Opus n/cap</c> line (with <c>peers not counted</c> when so) and the flights waiting for admission with why; nothing from a node that has not said.</summary>
    internal static IEnumerable<string> AdmissionLines(SnapshotEvent snapshot, TimeZoneInfo? zone = null, DateTimeOffset? now = null)
    {
        if (snapshot.Admission is { } admission)
        {
            yield return $"{admission.Line()}{(admission.Counted.Length > 0 ? ": " + string.Join(", ", admission.Counted) : "")}{(admission.OneFlightPerRepo ? "; one flight per repo" : "")}";
            foreach (var away in admission.PeersAway)
            {
                yield return away;
            }
            if (admission.WaitingOnPerson is { Length: > 0 } waiting)
            {
                yield return $"not counted: {waiting.Length} idle, waiting on a person or a job: {string.Join(", ", waiting)}";
            }
        }
        var tz = zone ?? TimeZoneInfo.Local;
        var at = now ?? DateTimeOffset.UtcNow;
        // PIL1780: a reason shared by two or more flights is said once, with the flights under it.
        foreach (var group in QueuedGroup.Of(QueuedFlight.Of(snapshot.Flights, snapshot.Legs, snapshot.Admission)))
        {
            if (group.Members.Length == 1)
            {
                var queued = group.Members[0];
                yield return $"waiting  {queued.Code}{(queued.MarkName() is { } mark ? $" [{mark}]" : "")}  {queued.Title}  ({PlaceWord(snapshot, queued.Code)}): {group.WhyAsOf(tz, at)}";
                continue;
            }
            yield return $"waiting ({group.Members.Length}): {group.WhyAsOf(tz, at)}";
            foreach (var queued in group.Members)
            {
                yield return $"  {queued.Code}{(queued.MarkName() is { } mark ? $" [{mark}]" : "")}  {queued.Title}  ({PlaceWord(snapshot, queued.Code)})";
            }
        }
    }

    /// <summary>The place word of the flight <paramref name="code"/> in <paramref name="snapshot"/> (<c>At the gate</c>); <c>Waiting</c> for a code it does not list.</summary>
    internal static string PlaceWord(SnapshotEvent snapshot, string code) =>
        snapshot.Flights.FirstOrDefault(f => f.Code == code) is { } flight ? FlightPlaces.Word(FlightPlaces.Of(flight, snapshot.Legs)) : "Waiting";

    /// <summary>
    /// The flights and their legs, a line each, and the live sessions. Landed flights are left out unless <paramref name="all"/>,
    /// with a line saying how many; a flight asked for by <paramref name="code"/>, or the newest, shows whatever its state.
    /// </summary>
    internal static string Status(SnapshotEvent snapshot, bool newestOnly = false, string? code = null, bool maintenance = false, bool? autopilot = null, bool all = false, IReadOnlyCollection<SendTimingRow>? sendTimings = null, IReadOnlyCollection<CommandTimingRow>? commandTimings = null, NodeHeapRow? heap = null, string? reboot = null, string? thisNode = null, bool? canRunGui = null, string? guiReason = null, DateTimeOffset? now = null, TimeZoneInfo? zone = null, string? ghCalls = null, string? ciCapacity = null)
    {
        var text = new System.Text.StringBuilder();
        if (!newestOnly && code is null && canRunGui is { } gui)
        {
            text.AppendLine(gui ? "gui  this node can run GUI jobs (pilot run --gui)" : $"gui  this node cannot run GUI jobs: {guiReason}");
        }
        if (!newestOnly && code is null && maintenance)
        {
            text.AppendLine("maintenance  on: this node takes no new flights (pilot settings set maintenance off)");
        }
        if (!newestOnly && code is null && reboot is { Length: > 0 })
        {
            text.AppendLine($"reboot  {reboot} (pilot node reboot status)");
        }
        if (!newestOnly && code is null && autopilot is { } piloting)
        {
            text.AppendLine(piloting
                ? "autopilot  on: the watchtower runs with a standing goal (only the person changes it: pilot settings set autopilot off)"
                : "autopilot  off (only the person changes it: pilot settings set autopilot on)");
        }
        if (!newestOnly && code is null && sendTimings is not null)
        {
            text.AppendLine($"sends  {SendTimingRow.Summary(sendTimings)}");
        }
        if (!newestOnly && code is null && commandTimings is not null)
        {
            text.AppendLine($"commands  {CommandTimingRow.Summary(commandTimings)}");
        }
        if (!newestOnly && code is null && snapshot.PullRequests?.ReadLine(thisNode, DateTimeOffset.UtcNow) is { } prRead)
        {
            text.AppendLine(prRead.Replace("PR read: ", "pr read  "));
        }
        if (!newestOnly && code is null)
        {
            foreach (var line in snapshot.FollowUps?.Lines() ?? [])
            {
                text.AppendLine(line);
            }
        }
        if (!newestOnly && code is null && heap is not null)
        {
            text.AppendLine($"heap  {heap.Line()}");
        }
        if (!newestOnly && code is null && !string.IsNullOrEmpty(ghCalls))
        {
            text.AppendLine($"gh  {ghCalls}");
        }
        if (!newestOnly && code is null && !string.IsNullOrEmpty(ciCapacity))
        {
            text.AppendLine($"ci  {ciCapacity}");
        }
        if (!newestOnly && code is null && snapshot.Usage?.Account is { } account)
        {
            text.AppendLine($"account  {account.Line()}");
        }
        if (!newestOnly && code is null && snapshot.Usage is { } usage && (usage.HasFigures || usage.Hold is not null))
        {
            foreach (var (label, line) in usage.Lines(now ?? DateTimeOffset.UtcNow, zone ?? TimeZoneInfo.Local))
            {
                text.AppendLine($"{label}  {line}");
            }
        }
        if (!newestOnly && code is null && snapshot.Machine is { } machine)
        {
            text.AppendLine($"machine  {machine.Line()}");
            foreach (var line in StrayLines(machine))
            {
                text.AppendLine(line);
            }
        }
        if (!newestOnly && code is null)
        {
            foreach (var line in AdmissionLines(snapshot, zone, now))
            {
                text.AppendLine(line);
            }
        }
        if (!newestOnly && code is null && snapshot.Ideas.Count(i => i.State == IdeaState.Noted) is > 0 and var noted)
        {
            text.AppendLine($"ideas  {noted} noted (pilot ideas)");
        }
        var flights = snapshot.Flights.OrderBy(f => f.State == FlightState.Landed).ThenByDescending(f => f.CreatedAt).ToList();
        if (newestOnly)
        {
            flights = [.. flights.OrderByDescending(f => f.CreatedAt).Take(1)];
        }
        if (code is not null)
        {
            flights = [.. flights.Where(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase))];
        }
        var landed = 0;
        if (!newestOnly && code is null && !all)
        {
            (flights, landed) = InTheAir(flights);
        }
        foreach (var flight in flights)
        {
            var state = FlightPlaces.StateWords(flight, snapshot.Legs, snapshot.Sessions, snapshot.Cards, zone ?? TimeZoneInfo.Local, now ?? DateTimeOffset.UtcNow, snapshot.Flights);
            var level = flight.HasPriorityField && flight.IssuePriority is { } set ? $", priority {IssuePriorities.Name(set).ToLowerInvariant()}" : "";
            text.AppendLine($"{flight.Code}  {flight.Title ?? flight.Item.Noun}  ({flight.Repo} {flight.Item.Display}, {state}{level})");
            text.AppendLine($"  plane {flight.Worktree} on {flight.Branch}{(flight.PullRequestUrl is { } url ? $", PR {url}" : "")}{(FlightWaiting.BranchText(flight) is { } branchText ? $"; {branchText}" : "")}");
            var asOf = now ?? DateTimeOffset.UtcNow;
            if (flight.Placement is { } placement)
            {
                text.AppendLine($"  {placement.Text}");
            }
            if (flight.Doing is { } doing)
            {
                text.AppendLine($"  {DoingText.Line(doing, zone, now)}");
            }
            text.AppendLine($"  {FlightEtas.Opened(flight, asOf, zone)}");
            if (FlightEtas.LineOf(flight, snapshot.Legs, asOf, zone) is { } etaLine)
            {
                text.AppendLine($"  {etaLine}");
            }
            foreach (var followUp in flight.RepoFollowUps)
            {
                text.AppendLine($"  follow-up {followUp.Line()}");
            }
            foreach (var leg in snapshot.Legs.Where(l => l.Flight == flight.Code).OrderBy(l => l.Order))
            {
                var steps = leg.Checklist.Length == 0 ? "" : $", {leg.Checklist.Count(i => i.Done)}/{leg.Checklist.Length} steps";
                var goArounds = (leg.GoArounds > 0 ? $", go-around {leg.GoArounds}" : "") + (Verbs.AttemptOf(leg) is { } attempt ? $", {attempt}" : "");
                text.AppendLine($"  {leg.Order}. {leg.Name}: {FlightWaiting.LegState(leg)}{steps}{goArounds}{(leg.Worker is { } w && leg.State == LegState.Flying ? $", worker {w}" : "")}{(FlightEtas.LegTimes(leg, asOf, zone) is { } times ? $", {times}" : "")}");
                if (CheckSides.Words(leg) is { } side)
                {
                    text.AppendLine($"     check side: {side}{(leg.CheckUrl is { } runUrl ? $" {runUrl}" : "")}");
                }
                foreach (var artifact in leg.Artifacts)
                {
                    text.AppendLine($"     artifact {artifact.Title}: {artifact.Location}");
                }
            }
        }
        if (!newestOnly && code is null)
        {
            if (flights.Count == 0)
            {
                text.AppendLine(landed > 0 ? "No flights in the air." : "No flights.");
            }
            if (landed > 0)
            {
                text.AppendLine(LandedHidden(landed));
            }
            foreach (var review in snapshot.PrReviews.Where(r => r.State != PrReviewState.Closed || r.Fixer is not null || r.FixClaim is not null || r is { DesignReads: 1, DesignAnswer: null }).OrderBy(r => r.StartedAt))
            {
                var how = PrReviewWords.Review(review);
                text.AppendLine($"PR {review.Repo}#{review.Number}  {review.Title ?? review.Url}  ({how}, at {review.Head[..Math.Min(9, review.Head.Length)]})");
                if (review.Fixer is not null)
                {
                    text.AppendLine($"  {PrReviewWords.Fix(review, snapshot.Sessions)}");
                }
                if (PrReviewWords.Claimed(review, snapshot.At) is { } claimed)
                {
                    text.AppendLine($"  {claimed}");
                }
                if (PrReviewWords.StatedEnd(review) is { } statedEnd)
                {
                    text.AppendLine($"  {statedEnd}");
                }
            }
            var open = snapshot.Cards.Where(c => c.State == CardState.Open && c.Bin != CardBin.Handled).ToList();
            if (open.Count > 0)
            {
                text.AppendLine($"{open.Count} open {(open.Count == 1 ? "card" : "cards")} ({open.Count(c => c.Bin == CardBin.Ring)} ringing): pilot cards");
            }
            var live = snapshot.Sessions.Where(s => s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle).ToList();
            text.AppendLine($"{live.Count} live {(live.Count == 1 ? "session" : "sessions")}{(live.Count > 0 ? ": " + string.Join(", ", live.Select(s => $"{s.Name} ({s.State.ToString().ToLowerInvariant()})")) : "")}");
        }
        return text.ToString();
    }

    /// <summary>The state as the listing writes it: a session that reported itself blocked is <c>blocked: message</c>, any other its state.</summary>
    private static string StateWord(SessionRow row) =>
        row.State == SessionState.Waiting && row.Reported == "blocked"
            ? (row.WaitingFor is { Length: > 0 } why ? $"blocked: {why}" : "blocked")
            : row.State.ToString().ToLowerInvariant();

    /// <summary>Every session, a line each: name, role and flight, state, model, context and spend.</summary>
    internal static string Sessions(IReadOnlyList<SessionRow> rows, string? machine = null)
    {
        var text = new System.Text.StringBuilder();
        foreach (var row in rows)
        {
            var flight = row.Flight is null ? "" : $" {row.Flight}{(row.Leg is { } leg ? "/" + leg : "")}";
            var budget = row.Budget is { } b ? $" of {b.ToString("N0", CultureInfo.InvariantCulture)}" : "";
            text.AppendLine($"{row.Id}  {MachineName.Shown(row.Name, machine)}  {row.Role.ToString().ToLowerInvariant()}{flight}  {StateWord(row)}  {row.Model ?? "-"}  {row.ContextTokens.ToString("N0", CultureInfo.InvariantCulture)}/{row.ContextWindow.ToString("N0", CultureInfo.InvariantCulture)}  {row.SpendWeighted.ToString("N0", CultureInfo.InvariantCulture)}{budget}  start: {row.StartReason ?? "-"}  end: {row.EndReason ?? "-"}  ended: {(row.EndedAt is { } endedAt ? endedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture) : "-")}{(row.WallSeconds is { } wall ? $"  wall: {(int)TimeSpan.FromSeconds(wall).TotalHours}h{TimeSpan.FromSeconds(wall).Minutes:00}m" : "")}{(row.EndedBecause is { } why ? $"  ({why})" : "")}");
        }
        return text.Length == 0 ? "No sessions.\n" : text.ToString();
    }

    /// <summary>How long an ended session stays in <c>pilot sessions</c> without <c>--all</c>.</summary>
    internal static readonly TimeSpan RecentSessions = TimeSpan.FromHours(24);

    /// <summary>
    /// What <c>pilot sessions</c> lists: every session with <paramref name="all"/>, else the live ones and those ended within
    /// <see cref="RecentSessions"/> of <paramref name="now"/>, with a last line counting the rest. A node keeps every session it
    /// ever had, and on DE1 (2026-11-30) the whole list was 3,377 rows, 765k characters: more than an mcp result may carry, so
    /// the live ones a watch asks for could not be read at all.
    /// </summary>
    internal static string Sessions(IReadOnlyList<SessionRow> rows, string? machine, bool all, DateTimeOffset now)
    {
        if (all)
        {
            return Sessions(rows, machine);
        }
        var since = now - RecentSessions;
        // Live is working, waiting or idle; an ended or failed row ages by its end, or by its start when the node never saw it end
        // (180 of DE1's rows read 'ended: -', sessions it did not launch whose process went).
        var shown = rows.Where(r => r.State is SessionState.Working or SessionState.Waiting or SessionState.Idle || (r.EndedAt ?? r.StartedAt) >= since).ToList();
        var older = rows.Count - shown.Count;
        var text = shown.Count == 0 && older > 0 ? "No session live or ended in the last 24 hours.\n" : Sessions(shown, machine);
        return older == 0 ? text : text + $"{older.ToString("N0", CultureInfo.InvariantCulture)} session{(older == 1 ? "" : "s")} ended before {since.ToUniversalTime().ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture)} not shown: pilot sessions --all\n";
    }
    private sealed partial class BuildContext
    {
        /// <summary>Makes the status, attachments and sessions: what the node holds, read.</summary>
        internal (Command, Command, Command) StatusCommands()
        {
            // status, sessions
            var allFlights = new Option<bool>("--all") { Description = "Landed flights too, not only the ones in the air" };
            var archivedFlights = new Option<bool>("--archived") { Description = "The archived flights (landed ones the node put away), newest landed first: code, title, PR and when it landed; --all lists the live state instead" };
            var archivedPage = new Option<int>("--page") { Description = "With --archived, which page (1 is the newest; a page holds " + ArchivedPageSize + ")", DefaultValueFactory = _ => 1 };
            var statusCode = new Argument<string?>("code") { Description = "One flight's code, as TIA1611: it shows whatever its state, an archived flight too (marked archived)", Arity = ArgumentArity.ZeroOrOne };
            var status = Action(new Command("status", "Flights in the air, their legs and artifacts, open cards, and live sessions; --all adds the landed flights not yet archived, --archived lists the archived ones") { Arguments = { statusCode }, Options = { allFlights, archivedFlights, archivedPage } }, async (parseResult, client, ct) =>
            {
                if (parseResult.GetValue(archivedFlights))
                {
                    var number = Math.Max(1, parseResult.GetValue(archivedPage));
                    var listed = await client.SendAsync(new CommandRequest { Verb = Verbs.ArchivedFlights, Target = Verbs.NodeTarget, Args = [((number - 1) * ArchivedPageSize).ToString(CultureInfo.InvariantCulture), ArchivedPageSize.ToString(CultureInfo.InvariantCulture)], Who = who }, ct);
                    if (listed is not { Success: true, Response: { Ok: true, ArchivedFlights: { } archivedRows } })
                    {
                        await output.WriteLineAsync($"refused: status --archived: {listed.Response?.Error ?? listed.Error}");
                        return 1;
                    }
                    await WriteAsync(parseResult.GetValue(outputFormat), () => ArchivedList(archivedRows, number, markdown: false), () => ArchivedList(archivedRows, number, markdown: true));
                    return 0;
                }
                var asked = parseResult.GetValue(statusCode);
                var files = new HashSet<string>();
                // A plain status shows what is in play, and so does a flight in the air (its sessions are all in play). A landed flight, one the
                // snapshot lacks, or --all (the landed ones) shows its closed cards and ended jobs too, which is history.
                var everyOne = parseResult.GetValue(allFlights);
                var snapshot = await SnapshotAsync(client, ct, history: everyOne,
                    historyIf: asked is { Length: > 0 } ? s => s.Flights.FirstOrDefault(f => string.Equals(f.Code, asked, StringComparison.OrdinalIgnoreCase)) is not { State: not FlightState.Landed } : null);
                if (asked is { Length: > 0 } && !snapshot.Flights.Any(f => string.Equals(f.Code, asked, StringComparison.OrdinalIgnoreCase)))
                {
                    var code = asked.ToUpperInvariant();
                    CommandResult? looked = null;
                    string? failed = null;
                    try
                    {
                        var read = await client.SendAsync(new CommandRequest { Verb = Verbs.ArchivedFlight, Target = Verbs.FlightTarget(code), Who = who }, ct);
                        looked = read.Response;
                        failed = looked?.Error ?? read.Error;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
                    {
                        failed = ex.Message;
                    }
                    if (looked is { Ok: true, ArchivedFlight: { } whole })
                    {
                        var shown = snapshot with { Flights = [whole.Flight], Legs = whole.Legs };
                        var mark = $"archived {Date(whole.Row.ArchivedAt)}, landed {(whole.Row.LandedAt is { } landedAt ? Date(landedAt) : "(not stamped)")}; pilot flight archive {whole.Row.Code} --undo brings it back";
                        await WriteAsync(parseResult.GetValue(outputFormat), () => $"archived  {mark}\n" + Status(shown, code: whole.Row.Code),
                            links => $"_archived: {mark}_\n\n" + StatusMarkdown.Build(shown, all: true, code: whole.Row.Code, links: links, node: OtherNode(parseResult), files: files), files);
                        return 0;
                    }
                    // Not in the snapshot and, as the node answered, not archived either: no flight. Any other answer says nothing about it (#2126).
                    if (looked is not { Ok: false } || looked.Error != ArchiveWords.NotArchived(code))
                    {
                        await output.WriteLineAsync($"refused: status {asked}: there is no flight {code} in what the node holds, and its archive could not be read: {failed ?? "no answer"}");
                        return 1;
                    }
                    var on = OtherNode(parseResult);
                    if (on is null)
                    {
                        try
                        {
                            var self = await client.GetNodeAsync(ct);
                            on = self.MachinePrefix.Length > 0 ? self.MachinePrefix : self.MachineName;
                        }
                        catch (HttpRequestException)
                        {
                            // Its name is for the sentence only.
                        }
                    }
                    await output.WriteLineAsync($"refused: status {asked}: there is no flight {code} on {on ?? "this node"}");
                    return 1;
                }
                var maintenance = false;
                string? reboot = null;
                bool? autopilot = null;
                bool? canRunGui = null;
                string? guiReason = null;
                string? dataFolder = null;
                string? thisNode = null;
                SendTimingRow[]? timings = null;
                CommandTimingRow[]? commandTimings = null;
                NodeHeapRow? heap = null;
                string? ghCalls = null;
                string? ciCapacity = null;
                try
                {
                    var info = await client.GetNodeAsync(ct);
                    timings = info.SendTimings ?? [];
                    commandTimings = info.CommandTimings ?? [];
                    heap = info.Heap;
                    ghCalls = info.GhCalls;
                    ciCapacity = info.CiCapacity;
                    maintenance = info.Maintenance;
                    reboot = info.Reboot;
                    autopilot = info.Autopilot;
                    canRunGui = info.CanRunGui;
                    guiReason = info.GuiReason;
                    dataFolder = info.DataFolder;
                    thisNode = info.MachinePrefix.Length > 0 ? info.MachinePrefix : info.MachineName;
                }
                catch (HttpRequestException)
                {
                    // The node's own word on itself is a line more: the flights and sessions are what status is for.
                }
                var everyFlight = parseResult.GetValue(allFlights);
                var format = parseResult.GetValue(outputFormat);
                // Only Markdown shows the pictures: plain text does not, and auto is plain with no terminal to render for.
                var copies = format is "plain" or "text" || format is "auto" or null && rich is null ? new Dictionary<string, string>() : await AttachmentCopies.ResolveAsync(AttachmentCopies.Of(snapshot), client, dataFolder, ct);
                await WriteAsync(format, () => Status(snapshot, code: asked, maintenance: maintenance, autopilot: autopilot, all: everyFlight, sendTimings: timings, commandTimings: commandTimings, heap: heap, reboot: reboot, thisNode: thisNode, canRunGui: canRunGui, guiReason: guiReason, ghCalls: ghCalls, ciCapacity: ciCapacity),
                    links => StatusMarkdown.Build(snapshot, maintenance, autopilot, everyFlight, copies, timings, commandTimings, heap, reboot, thisNode, asked, ghCalls: ghCalls, ciCapacity: ciCapacity, links: links, node: OtherNode(parseResult), files: files), files);
                return 0;
            });
            var attachmentsOwner = new Argument<string?>("flight-or-session") { Description = "A flight's code or a session's name; none lists every one", Arity = ArgumentArity.ZeroOrOne };
            var attachments = Action(new Command("attachments", "The images the node keeps copies of, with where each is") { Arguments = { attachmentsOwner } }, async (p, client, ct) =>
            {
                // The images of ended sessions and closed cards are listed too: history.
                var snapshot = await SnapshotAsync(client, ct, history: true);
                var owner = p.GetValue(attachmentsOwner);
                string? dataFolder = null;
                try
                {
                    dataFolder = (await client.GetNodeAsync(ct)).DataFolder;
                }
                catch (HttpRequestException)
                {
                    // The paths then fall back to the default data folder's layout; a copy not found there is shown missing.
                }
                var copies = AttachmentCopies.Of(snapshot, owner);
                await output.WriteAsync(AttachmentCopies.List(copies, await AttachmentCopies.ResolveAsync(copies, client, dataFolder, ct), client, dataFolder, owner));
                return 0;
            });
            var allSessions = new Option<bool>("--all") { Description = "Every session the node ever had, not only the live ones and those ended in the last 24 hours" };
            var sessions = Action(new Command("sessions", "The Claude sessions on the machine: the live ones and those ended in the last 24 hours; --all lists every one") { Options = { allSessions } }, async (parseResult, client, ct) =>
            {
                await output.WriteAsync(Sessions(await client.GetSessionsAsync(ct), await MachineAsync(client, ct), parseResult.GetValue(allSessions), DateTimeOffset.UtcNow));
                return 0;
            });

            return (status, attachments, sessions);
        }

        /// <summary>Makes the summarise, review-cost and summary: the kept summary and what reviews cost.</summary>
        internal (Command, Command, Command) SummaryCommands()
        {
            // summarise: the one-off summary call makes it from what the node holds (never the watchtower), kept on the node for every client.
            var summariseFlight = new Argument<string?>("flight") { Description = "The flight's code; leave it out for every flight in play", Arity = ArgumentArity.ZeroOrOne };
            var summarise = Action(new Command("summarise", "Summarise the flights in play (or one flight) now, with one summary call (never the watchtower): what needs you, where it is") { Arguments = { summariseFlight } },
                (p, client, ct) => Send(client, Verbs.Summarise, p.GetValue(summariseFlight) is { Length: > 0 } code ? Verbs.FlightTarget(code) : Verbs.NodeTarget, [], who, ct));
            // review-cost: what reviews cost per landed flight, from the reviewer transcripts; a read, nothing is changed.
            var costSince = new Option<string?>("--since") { Description = "Flights landed on or after this date (2026-10-22)" };
            var costUntil = new Option<string?>("--until") { Description = "Flights landed on or before this date" };
            var costRepo = new Option<string?>("--repo") { Description = "Only this repo's flights (its name, as in pilot status)" };
            var reviewCost = Action(new Command("review-cost", "What reviews cost per landed flight: its reviewer sessions (round, model, head) and their tokens, with totals and a per-flight average")
                { Options = { costSince, costUntil, costRepo } },
                (p, client, ct) =>
                {
                    List<string> args = [];
                    foreach (var (flag, option) in new[] { ("--since", costSince), ("--until", costUntil), ("--repo", costRepo) })
                    {
                        if (p.GetValue(option) is { Length: > 0 } value)
                        {
                            args.AddRange([flag, value]);
                        }
                    }
                    return Send(client, Verbs.ReviewCost, Verbs.NodeTarget, [.. args], who, ct);
                });
            // summary: the kept summary, or one made when there is none or --fresh asks; the fleet's records are the node's to gather.
            var summaryOf = new Argument<string?>("flight") { Description = "The flight's code; leave it out for every flight in play on this node", Arity = ArgumentArity.ZeroOrOne };
            var summaryFresh = new Option<bool>("--fresh") { Description = "Make a new one now (one summary call, never the watchtower) instead of showing the kept one" };
            var summaryFleet = new Option<bool>("--fleet") { Description = "Every node this machine holds a grant for, not only this node: their records are fetched from each node" };
            var summary = Action(new Command("summary", "The kept summary (needs you, where it is) with its age, tokens and cost; made now when there is none or with --fresh. Use it to answer 'where are we'")
                { Arguments = { summaryOf }, Options = { summaryFresh, summaryFleet } },
                async (p, client, ct) =>
                {
                    var snapshot = await SnapshotAsync(client, ct);
                    string scope;
                    string target;
                    string[] args = [];
                    if (p.GetValue(summaryOf) is { Length: > 0 } named)
                    {
                        if (p.GetValue(summaryFleet))
                        {
                            throw new UsageException("--fleet is about every node's flights; leave the flight out, or leave --fleet out");
                        }
                        if (snapshot.Flights.FirstOrDefault(f => string.Equals(f.Code, named, StringComparison.OrdinalIgnoreCase)) is not { } flight)
                        {
                            await output.WriteLineAsync($"refused: summary {named}: there is no flight {named}");
                            return 1;
                        }
                        (scope, target) = (flight.Code, Verbs.FlightTarget(flight.Code));
                    }
                    else if (p.GetValue(summaryFleet))
                    {
                        (scope, target, args) = (SummaryRow.AllNodesScope, Verbs.NodeTarget, [SummaryRow.FleetArgument]);
                    }
                    else
                    {
                        (scope, target) = (SummaryRow.FleetScope, Verbs.NodeTarget);
                    }

                    var kept = snapshot.Summaries.FirstOrDefault(s => s.Scope == scope);
                    string? made = null;
                    if (kept is null || p.GetValue(summaryFresh))
                    {
                        var sender = await SenderAsync(client, hereSocket, who, bySession, byAgent, cwd, sessionId, ct);
                        var envelope = await client.SendAsync(new CommandRequest { Verb = Verbs.Summarise, Target = target, Args = args, Who = sender, Agent = byAgent }, ct);
                        if (envelope is not { Success: true, Response: { Ok: true } result })
                        {
                            await output.WriteLineAsync($"refused: summarise {target}: {envelope.Response?.Error ?? envelope.Error}");
                            return 1;
                        }
                        made = result.Made;
                        kept = (await SnapshotAsync(client, ct)).Summaries.FirstOrDefault(s => s.Scope == scope);
                    }

                    if (kept is null)
                    {
                        // The node kept none to read back (it was restarted between the two reads): the answer it gave is still the answer.
                        await output.WriteLineAsync(made is { Length: > 0 } ? made : $"pilot: the node holds no summary of {SummaryMarkdown.About(scope)}");
                        return made is { Length: > 0 } ? 0 : 1;
                    }
                    var now = DateTimeOffset.UtcNow;
                    await WriteAsync(p.GetValue(outputFormat), () => SummaryMarkdown.Plain(kept, now), () => SummaryMarkdown.Build(kept, now));
                    return 0;
                });

            return (summarise, reviewCost, summary);
        }
    }
}
