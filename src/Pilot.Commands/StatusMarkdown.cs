using System.Text;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// <c>pilot status</c> as Markdown, for <c>--output-format markdown</c> and, rendered by Console.Lib's
/// <c>MarkdownOutput</c>, for <c>rich</c>: the same facts as <see cref="PilotCommand.Status"/>, with the issue and PR as
/// links, each flight's legs in a table, and a leg's screenshot shown where the terminal can show it.
/// </summary>
internal static class StatusMarkdown
{
    /// <param name="node">Another node's name, when the snapshot is that one's: a path in it is on that machine, and is only words here.</param>
    /// <param name="files">Gets each file of this machine that the text names, as it stands there (<see cref="RichOutput"/>).</param>
    internal static string Build(SnapshotEvent snapshot, bool maintenance = false, bool? autopilot = null, bool all = false, IReadOnlyDictionary<string, string>? copies = null, IReadOnlyCollection<SendTimingRow>? sendTimings = null, IReadOnlyCollection<CommandTimingRow>? commandTimings = null, NodeHeapRow? heap = null, string? reboot = null, string? thisNode = null, string? code = null, DateTimeOffset? now = null, TimeZoneInfo? zone = null, string? ghCalls = null, string? ciCapacity = null, bool links = false, string? node = null, ISet<string>? files = null)
    {
        var text = new StringBuilder();
        text.AppendLine("# pilot status").AppendLine();
        var facts = new List<string>();
        if (maintenance)
        {
            facts.Add("**maintenance** on: this node takes no new flights (`pilot settings set maintenance off`)");
        }
        if (reboot is { Length: > 0 })
        {
            facts.Add($"**reboot** {reboot} (`pilot node reboot status`)");
        }
        if (autopilot is { } piloting)
        {
            facts.Add(piloting
                ? "**autopilot** on: the watchtower runs with a standing goal (only the person changes it: `pilot settings set autopilot off`)"
                : "**autopilot** off (only the person changes it: `pilot settings set autopilot on`)");
        }
        if (sendTimings is not null)
        {
            facts.Add($"**sends** {Text(SendTimingRow.Summary(sendTimings))}");
        }
        if (commandTimings is not null)
        {
            facts.Add($"**commands** {Text(CommandTimingRow.Summary(commandTimings))}");
        }
        if (snapshot.PullRequests?.ReadLine(thisNode, DateTimeOffset.UtcNow) is { } prRead)
        {
            facts.Add($"**pr read** {Text(prRead.Replace("PR read: ", ""))}");
        }
        if (heap is not null)
        {
            facts.Add($"**heap** {Text(heap.Line())}");
        }
        if (!string.IsNullOrEmpty(ghCalls))
        {
            facts.Add($"**gh** {Text(ghCalls)}");
        }
        if (!string.IsNullOrEmpty(ciCapacity))
        {
            facts.Add($"**ci** {Text(ciCapacity)}");
        }
        if (snapshot.Usage?.Account is { } account)
        {
            facts.Add($"**account** {Text(account.Line())}");
        }
        if (snapshot.Usage is { } usage && (usage.HasFigures || usage.Hold is not null))
        {
            foreach (var (label, line) in usage.Lines(now ?? DateTimeOffset.UtcNow, zone ?? TimeZoneInfo.Local))
            {
                facts.Add($"**{label}** {Text(line)}");
            }
        }
        if (snapshot.Machine is { } machine)
        {
            facts.Add($"**machine** {Text(machine.Line())}");
            if (machine.Strays.Length > 0)
            {
                facts.Add($"**strays** {machine.Strays.Length} on {(node is null ? "this machine" : Text(node))}: {Text(string.Join("; ", machine.Strays.Select(s => s.Line())))}");
            }
        }
        if (snapshot.Admission is { } admission)
        {
            facts.Add($"**{Text(admission.Line())}**{(admission.Counted.Length > 0 ? ": " + Text(string.Join(", ", admission.Counted)) : "")}");
            foreach (var away in admission.PeersAway)
            {
                facts.Add(Text(away));
            }
        }
        // PIL1780: a reason shared by two or more flights is said once, with the flights as a nested list.
        foreach (var group in QueuedGroup.Of(QueuedFlight.Of(snapshot.Flights, snapshot.Legs, snapshot.Admission)))
        {
            var why = Text(group.WhyAsOf(zone ?? TimeZoneInfo.Local, now ?? DateTimeOffset.UtcNow));
            if (group.Members.Length == 1)
            {
                var queued = group.Members[0];
                facts.Add($"**waiting** {queued.Code}{(queued.MarkName() is { } mark ? $" ({mark})" : "")} {Text(queued.Title ?? "")} ({PilotCommand.PlaceWord(snapshot, queued.Code)}): {why}");
                continue;
            }
            facts.Add($"**waiting ({group.Members.Length})** {why}" + string.Concat(group.Members.Select(q =>
                $"\n  - {q.Code}{(q.MarkName() is { } mark ? $" ({mark})" : "")} {Text(q.Title ?? "")} ({PilotCommand.PlaceWord(snapshot, q.Code)})")));
        }
        if (facts.Count > 0)
        {
            foreach (var fact in facts)
            {
                text.AppendLine($"- {fact}");
            }
            text.AppendLine();
        }

        text.AppendLine("## Flights").AppendLine();
        var flights = snapshot.Flights.OrderBy(f => f.State == FlightState.Landed).ThenByDescending(f => f.CreatedAt).ToList();
        var landed = 0;
        if (code is not null)
        {
            flights = [.. flights.Where(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase))];
        }
        else if (!all)
        {
            (flights, landed) = PilotCommand.InTheAir(flights);
        }
        if (flights.Count == 0)
        {
            text.AppendLine(landed > 0 ? "No flights in the air." : "No flights.").AppendLine();
        }
        if (landed > 0)
        {
            text.AppendLine($"_{PilotCommand.LandedHidden(landed, "`pilot status --all`")}_").AppendLine();
        }
        foreach (var flight in flights)
        {
            var state = FlightPlaces.StateWords(flight, snapshot.Legs, snapshot.Sessions, snapshot.Cards, zone ?? TimeZoneInfo.Local, now ?? DateTimeOffset.UtcNow, snapshot.Flights);
            text.AppendLine($"### {flight.Code} · {Text(flight.Title ?? flight.Item.Noun)}").AppendLine();
            var issue = $"{flight.Repo} {flight.Item.Display}";
            var line = new List<string>
            {
                // A card named in the state (the CI cap's) is a link when the output is rich.
                $"**{(links ? CardLinks.Markdown(Text(state), node) : Text(state))}**",
                IssueUrl(flight) is { } issueUrl ? $"[{Text(issue)}]({issueUrl})" : Text(issue),
            };
            if (flight.PullRequestUrl is { } url)
            {
                line.Add($"[PR {Text(PullNumber(url) is { } n ? $"#{n}" : url)}]({url})");
            }
            line.Add($"plane `{flight.Worktree}` on `{flight.Branch}`");
            if (FlightWaiting.BranchText(flight) is { } branchText)
            {
                line.Add(Text(branchText));
            }
            var asOf = now ?? DateTimeOffset.UtcNow;
            line.Add(Text(FlightEtas.Opened(flight, asOf, zone)));
            if (FlightEtas.LineOf(flight, snapshot.Legs, asOf, zone) is { } etaLine)
            {
                line.Add(Text(etaLine));
            }
            if (flight.Placement is { } placement)
            {
                line.Add(Text(placement.Text));
            }
            if (flight.Tokens is > 0 and var tokens)
            {
                line.Add($"{tokens.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} tokens so far");
            }
            text.AppendLine(string.Join(" · ", line)).AppendLine();
            if (flight.Doing is { } doing)
            {
                text.AppendLine(Text(DoingText.Line(doing, zone, now))).AppendLine();
            }

            if (flight.RepoFollowUps.Length > 0)
            {
                text.AppendLine("Follow-ups in other repos:").AppendLine();
                foreach (var followUp in flight.RepoFollowUps)
                {
                    text.AppendLine($"- {Text(followUp.Line())}");
                }
                text.AppendLine();
            }

            var legs = snapshot.Legs.Where(l => l.Flight == flight.Code).OrderBy(l => l.Order).ToList();
            if (legs.Count > 0)
            {
                text.AppendLine("| # | Leg | State | Steps | Worker | Started | Finished |");
                text.AppendLine("|--:|-----|-------|------:|--------|---------|----------|");
                foreach (var leg in legs)
                {
                    var legState = FlightWaiting.LegState(leg) + (leg.GoArounds > 0 ? $", go-around {leg.GoArounds}" : "") + (Verbs.AttemptOf(leg) is { } attempt ? $", {attempt}" : "");
                    var steps = leg.Checklist.Length == 0 ? "" : $"{leg.Checklist.Count(i => i.Done)}/{leg.Checklist.Length}";
                    var worker = leg.Worker is { } w && leg.State == LegState.Flying ? Text(w) : "";
                    // One rule for a leg's times: the text status, the Flights page and the dump read the same parts.
                    var (startedAt, finishedAt) = FlightEtas.LegTimeParts(leg, asOf, zone);
                    var started = startedAt ?? "";
                    var finished = finishedAt ?? "";
                    text.AppendLine($"| {leg.Order} | {Text(leg.Name)} | {Text(legState)} | {steps} | {worker} | {started} | {finished} |");
                }
                text.AppendLine();
            }
            foreach (var leg in legs.Where(l => l.Artifacts.Length > 0))
            {
                foreach (var artifact in leg.Artifacts)
                {
                    // The node's copy outlives the plane's file, so it is what is shown when there is one.
                    var kept = artifact.Attachment is { } id && copies is not null && copies.TryGetValue(id, out var copy) ? copy : null;
                    var web = kept is null && artifact.Location.Contains("://", StringComparison.Ordinal);
                    var elsewhere = kept is null && !web ? artifact.MadeOn ?? node : null;
                    var shown = Slashed(kept ?? artifact.Location);
                    if (!web && elsewhere is null)
                    {
                        files?.Add(shown);
                    }
                    text.AppendLine(elsewhere is not null
                        ? $"- {Text(leg.Name)}: {Text(artifact.Title)} ({Text(artifact.Location)} on {Text(elsewhere)})"
                        : !web && KeptImages.Extension(Path.GetExtension(shown)) is not null
                            ? $"![{Text(artifact.Title)}]({Destination(shown)})"
                            : $"- {Text(leg.Name)}: [{Text(artifact.Title)}]({Destination(shown)})");
                    text.AppendLine();
                }
            }
        }

        // A review stays listed while its fix is on, even once the review itself closed (#290).
        var reviews = snapshot.PrReviews.Where(r => r.State != PrReviewState.Closed || r.Fixer is not null || r.FixClaim is not null || r is { DesignReads: 1, DesignAnswer: null }).OrderBy(r => r.StartedAt).ToList();
        if (reviews.Count > 0)
        {
            text.AppendLine("## PR reviews").AppendLine();
            foreach (var review in reviews)
            {
                var how = PrReviewWords.Review(review);
                text.AppendLine($"- [{Text($"{review.Repo}#{review.Number}")}]({review.Url}) {Text(review.Title ?? "")} ({Text(how)}, at `{review.Head[..Math.Min(9, review.Head.Length)]}`)");
                if (review.Fixer is not null)
                {
                    text.AppendLine($"  - {Text(PrReviewWords.Fix(review, snapshot.Sessions))}");
                }
                if (PrReviewWords.Claimed(review, snapshot.At) is { } claimed)
                {
                    text.AppendLine($"  - {Text(claimed)}");
                }
                if (PrReviewWords.StatedEnd(review) is { } statedEnd)
                {
                    text.AppendLine($"  - {Text(statedEnd)}");
                }
            }
            text.AppendLine();
        }

        var open = snapshot.Cards.Where(c => c.State == CardState.Open && c.Bin != CardBin.Handled).ToList();
        if (open.Count > 0)
        {
            text.AppendLine("## Cards").AppendLine();
            text.AppendLine($"{open.Count} open {(open.Count == 1 ? "card" : "cards")} ({open.Count(c => c.Bin == CardBin.Ring)} ringing): `pilot cards`").AppendLine();
        }

        var live = snapshot.Sessions.Where(s => s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle).ToList();
        text.AppendLine("## Sessions").AppendLine();
        if (live.Count == 0)
        {
            text.AppendLine("No live sessions.");
        }
        foreach (var session in live)
        {
            text.AppendLine($"- **{Text(session.Name)}** {session.State.ToString().ToLowerInvariant()}");
        }
        return text.ToString();
    }

    private static string Text(string value) => Markdown.Text(value);

    /// <summary>The issue's page, from the PR's URL on the same repo; null with no PR yet, as the flight knows only the repo's folder.</summary>
    private static string? IssueUrl(FlightRow flight) =>
        flight.PullRequestUrl is { } url && url.LastIndexOf("/pull/", StringComparison.Ordinal) is var at and > 0
            ? $"{url[..at]}/issues/{flight.Issue}"
            : null;

    private static string? PullNumber(string url) =>
        url.LastIndexOf("/pull/", StringComparison.Ordinal) is var at and > 0 ? url[(at + "/pull/".Length)..].TrimEnd('/') : null;

    /// <summary>A Windows path with forward slashes, as a backslash before punctuation is an escape in Markdown; a URL as it is.</summary>
    private static string Slashed(string location) => location.Contains("://", StringComparison.Ordinal) ? location : location.Replace('\\', '/');

    /// <summary>A link's or image's destination: in angle brackets when it holds a space.</summary>
    private static string Destination(string target) => target.Contains(' ') ? $"<{target}>" : target;
}
