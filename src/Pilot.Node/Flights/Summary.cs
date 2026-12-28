using System.Globalization;
using System.Text;
using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// What the summary's one model call is shown: the node's flights as plain records, built only from what the node holds (each
/// flight's legs with state, checklist, go-arounds and report; its PR and review; its open cards; the sessions working on it)
/// and nothing it would have to look up or guess. Port of v1's <c>worker_records</c>. The call is told to quote hashes, test
/// names and results only from here, so a hash appears in these records only where the node holds it (a flight's PR head, its
/// review's head), shortened to <see cref="HashLength"/> characters.
/// </summary>
public static class SummaryRecords
{
    /// <summary>How many characters of a commit a record quotes.</summary>
    public const int HashLength = CommitRefs.ShortLength;

    /// <summary>The longest a report, a card's detail or a review's findings run in a record before they are cut.</summary>
    public const int MaxReport = 1500;

    /// <summary>The longest of what a leg says, in the fleet's records: every leg is a line there, not a section (#1412).</summary>
    public const int MaxDoneReport = 240;

    /// <summary>The longest a review's verdict line runs in the fleet's records: its first line, not its report (#1412).</summary>
    public const int MaxVerdict = 200;

    /// <summary>How many of a PR review's findings the fleet's records place (path and line, never the words) before they count the rest.</summary>
    public const int MaxPlaces = 5;

    /// <summary>
    /// A cheap fingerprint of what the fleet summary reads: the hash of <see cref="Fleet"/>'s records taken as of a fixed time, so the
    /// clock alone never changes it (nor do ages, which only the passing of time turns stale). Empty when there is nothing to say.
    /// </summary>
    public static string Fingerprint(NodeState state, StaleBounds? bounds = null) =>
        Fleet(state, DateTimeOffset.UnixEpoch, bounds) is { } records
            ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(records)))
            : "";

    /// <summary>
    /// The records of every flight in play (not landed), the open cards about none of them and the PR reviews not closed; nothing of a
    /// flight that has landed, not even an open card about it (stale: the landing closes its cards, and <see cref="CloseLandedCards"/>
    /// closes one left over), so the summary has nothing of it to relay (#797); null
    /// when there is nothing of that to say, which a summary does not spend a call on.
    /// </summary>
    public static string? Fleet(NodeState state, DateTimeOffset now, StaleBounds? bounds = null)
    {
        var held = HeldForAll(state);
        var inPlay = held.Flights.Where(f => f.State != FlightState.Landed).OrderBy(f => f.CreatedAt).ThenBy(f => f.Code, StringComparer.Ordinal).ToList();
        var landed = held.Flights.Where(f => f.State == FlightState.Landed).Select(f => f.Code).ToList();
        // An open card about a flight that has landed is never a need (its cards are closed at the landing, so one left is stale): it is
        // left out of the records altogether.
        var strays = held.Cards.Where(c => c.State == CardState.Open && c.Held is null && c.Kind != Digest.Kind && !inPlay.Any(f => About(c, f.Code)) && !landed.Any(code => About(c, code)))
            .OrderBy(c => c.At).ToList();
        var reviews = held.PrReviews.Where(r => r.State != PrReviewState.Closed).OrderBy(r => r.StartedAt).ToList();
        if (inPlay.Count == 0 && strays.Count == 0 && reviews.Count == 0)
        {
            return null;
        }

        var text = new StringBuilder();
        var stale = StaleSection.Read(state, now, bounds ?? new StaleBounds());
        foreach (var line in StaleSection.Lines(stale, state.Flights()))
        {
            text.AppendLine(line);
        }
        if (stale.Count > 0)
        {
            text.AppendLine();
        }
        text.AppendLine(CultureInfo.InvariantCulture, $"Records of the node as of {Stamp(now)}: {Count(inPlay.Count, "flight")} in play.");
        foreach (var flight in inPlay)
        {
            text.AppendLine();
            Flight(text, held, flight, detail: false);
        }
        if (strays.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("Open cards about no flight in play:");
            foreach (var card in strays)
            {
                Card(text, card, "  ");
            }
        }
        if (reviews.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("PR reviews not closed:");
            foreach (var review in reviews)
            {
                PrReview(text, review);
            }
        }
        return text.ToString().TrimEnd();
    }

    // What the node holds, without the cards that are shown on this machine only: another machine asks for these records, and is sent the summary this one makes of them.
    private static SnapshotEvent HeldForAll(NodeState state)
    {
        var held = state.Snapshot();
        return held with { Cards = [.. held.Cards.Where(c => !c.ThisMachineOnly)] };
    }

    /// <summary>The records of one flight, landed or not, as of <paramref name="now"/>; null when the node has no flight of that code.</summary>
    public static string? Flight(NodeState state, string code, DateTimeOffset now)
    {
        var held = HeldForAll(state);
        if (held.Flights.FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)) is not { } flight)
        {
            return null;
        }

        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Records of flight {flight.Code} as of {Stamp(now)}.");
        text.AppendLine();
        Flight(text, held, flight, detail: true);
        return text.ToString().TrimEnd();
    }

    // The place in the owner's words; the owner's hold has its own line right after, so it is not said twice.
    private static string StateWords(SnapshotEvent snapshot, FlightRow flight) =>
        flight.State == FlightState.Landed || flight.OnHold is not null
            ? FlightPlaces.Lower(FlightPlaces.Of(flight, snapshot.Legs))
            : FlightPlaces.StateWords(flight, snapshot.Legs, snapshot.Sessions, snapshot.Cards, TimeZoneInfo.Local, DateTimeOffset.UtcNow, snapshot.Flights);

    private static void Flight(StringBuilder text, SnapshotEvent held, FlightRow flight, bool detail)
    {
        var title = flight.Title is { Length: > 0 } t ? $" \"{t}\"" : "";
        text.AppendLine(CultureInfo.InvariantCulture, $"Flight {flight.Code}: {flight.Repo} {flight.Item.Noun}{title}.");
        text.AppendLine(CultureInfo.InvariantCulture, $"  State: {StateWords(held, flight)}{(flight.FoldedInto is { } into ? $" (folded into {into})" : "")}. Branch {flight.Branch} from {flight.Base}. Created {Stamp(flight.CreatedAt)}{(flight.LandedAt is { } landed ? $", landed {Stamp(landed)}" : "")}.");
        if (FlightWaiting.OnHoldText(flight) is { } onHold)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  {onHold}. The owner's hold: nothing starts or goes out for this flight until it is released.");
        }
        if (flight.FoldedIn.Length > 0)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  Folded in: {string.Join(", ", flight.FoldedIn.Select(f => $"#{f.Number} (from {f.From})"))}.");
        }
        foreach (var overlap in flight.Overlaps.Where(o => o.Answer == OverlapAnswer.Pending))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  Overlap with {overlap.Other} awaits the person's answer: {Clip(overlap.Why, 300)}");
        }

        if (flight.PullRequest is { } pr)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  PR #{pr}{(flight.PullRequestUrl is { } url ? $" {url}" : "")}{(flight.GitHubHead is { } head ? $", head {CommitRefs.Short(head)}" : "")}.");
            if (flight.MergeQueue is { } queue)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"  Merge: {queue}.");
            }
            else if (flight.MergeWhenGreen is { Length: > 0 })
            {
                text.AppendLine("  Merge: asked for, waiting for the PR's checks to pass.");
            }
            if (flight.GitHubDisagrees is { } disagrees)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"  GitHub disagrees with the node: {Clip(disagrees, 300)}");
            }
        }
        if (flight.Review is { } review)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"  Review: {review.State.ToString().ToLowerInvariant()}, started {Stamp(review.StartedAt)}{(review.FinishedAt is { } done ? $", finished {Stamp(done)}" : "")}{(review.ReviewedHead is { } read ? $", read head {CommitRefs.Short(read)}" : "")}{(review.Label is { } label ? $", label {label}" : "")}.");
            // The fleet's records say the review's verdict, its first line, not its report: a summary of every flight never needs the findings,
            // and each ask carried up to 1,500 characters a flight of them (#1412). One flight's records keep the report.
            if (review.Report is { Length: > 0 } report)
            {
                if (detail)
                {
                    text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  Review report: {Clip(report, MaxReport)}"));
                }
                else if (FirstLine(report) is { Length: > 0 } verdict)
                {
                    text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  Review verdict: {Clip(verdict, MaxVerdict)}"));
                }
            }
        }

        var legs = held.Legs.Where(l => string.Equals(l.Flight, flight.Code, StringComparison.Ordinal)).OrderBy(l => l.Order).ToList();
        text.AppendLine(legs.Count == 0 ? "  Legs: none planned." : "  Legs:");
        foreach (var leg in legs)
        {
            Leg(text, leg, detail);
        }

        var cards = held.Cards.Where(c => c.State == CardState.Open && About(c, flight.Code)).OrderBy(c => c.At).ToList();
        if (cards.Count > 0)
        {
            text.AppendLine("  Open cards:");
            foreach (var card in cards)
            {
                Card(text, card, "    ", detail);
            }
        }

        var sessions = held.Sessions.Where(s => string.Equals(s.Flight, flight.Code, StringComparison.OrdinalIgnoreCase) && s.State != SessionState.Ended && !s.Archived)
            .OrderBy(s => s.StartedAt).ToList();
        if (sessions.Count > 0)
        {
            text.AppendLine("  Sessions working on it:");
            foreach (var session in sessions)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"    {session.Name} ({session.Role.ToString().ToLowerInvariant()}{(session.Leg is { } leg ? $", leg {leg}" : "")}): {session.State.ToString().ToLowerInvariant()}{(session.State == SessionState.Waiting && (session.Asking ?? session.WaitingFor) is { } asks ? $" on {Clip(asks, 200)}" : "")}{(session.ApiError is { } error ? $", stopped by {error}" : "")}{(session.LastResponseAt is { } at ? $", last answered {Stamp(at)}" : "")}.");
            }
        }
    }

    private static void Leg(StringBuilder text, LegRow leg, bool detail)
    {
        var goArounds = leg.GoArounds > 0 ? $", {Count(leg.GoArounds, "go-around")}" : "";
        if (!detail && leg.State == LegState.Done)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"    {leg.Order}. {leg.Name}: done{goArounds}.{(leg.Report is { Length: > 0 } r ? $" Report: {Clip(r, MaxDoneReport)}" : "")}");
            return;
        }
        if (!detail)
        {
            // Every leg of the fleet's records is one line (#1412): its state, how far its checklist is (a count, not the items), and what it
            // last said, short. Its goal, done-when and checklist are one flight's records, where what has been done is what is asked.
            var ticked = leg.Checklist.Length > 0 ? $", {leg.Checklist.Count(i => i.Done)} of {leg.Checklist.Length} steps ticked" : "";
            var noGo = leg.Validation == LegValidation.NoGo && leg.ValidationReport is { Length: > 0 } why ? $" Validator's no-go: {Clip(why, MaxVerdict)}" : "";
            text.AppendLine(CultureInfo.InvariantCulture,
                $"    {leg.Order}. {leg.Name}: {FlightWaiting.LegState(leg)}{goArounds}{(leg.Worker is { } w ? $", worker {w}" : "")}{(leg.Validation != LegValidation.None ? $", validation {leg.Validation.ToString().ToLowerInvariant()}" : "")}{ticked}.{noGo}{(leg.Report is { Length: > 0 } said ? $" Report: {Clip(said, MaxDoneReport)}" : "")}");
            return;
        }

        text.AppendLine(CultureInfo.InvariantCulture, $"    {leg.Order}. {leg.Name}: {FlightWaiting.LegState(leg)}{goArounds}{(leg.Worker is { } worker ? $", worker {worker}" : "")}{(leg.Validation != LegValidation.None ? $", validation {leg.Validation.ToString().ToLowerInvariant()}" : "")}.");
        text.AppendLine(CultureInfo.InvariantCulture, $"       Goal: {Clip(leg.Goal, 400)}");
        text.AppendLine(CultureInfo.InvariantCulture, $"       Done when: {Clip(leg.DoneWhen, 400)}");
        if (leg.Checklist.Length > 0)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"       Checklist, {leg.Checklist.Count(i => i.Done)} of {leg.Checklist.Length} ticked:");
            foreach (var item in leg.Checklist)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"         [{(item.Done ? 'x' : ' ')}] {Clip(item.Text, 200)}");
            }
        }
        if (leg.State == LegState.Flying && leg.StartedAt is { } started)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"       Started {Stamp(started)}.");
        }
        if (leg.ValidationReport is { Length: > 0 } validation && leg.Validation == LegValidation.NoGo)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"       Its validator's no-go: {Clip(validation, 600)}");
        }
        if (leg.Report is { Length: > 0 } report)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"       Report: {Clip(report, MaxReport)}");
        }
    }

    // A card in the fleet's records is its title and choices (#1412); one flight's records keep its detail too.
    private static void Card(StringBuilder text, CardRow card, string indent, bool detail = false)
    {
        text.AppendLine(CultureInfo.InvariantCulture, $"{indent}{card.Id} ({card.Bin.ToString().ToLowerInvariant()}, {card.Kind}): {card.Title}");
        if (detail && card.Detail is { Length: > 0 } said)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"{indent}  {Clip(said, 400)}");
        }
        if (card.Choices.Length > 0)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"{indent}  Choices: {string.Join("; ", card.Choices.Select(c => c.Status is { } status ? $"{c.Label} ({status})" : c.Label))}");
        }
    }

    private static void PrReview(StringBuilder text, PrReviewRow review)
    {
        text.AppendLine(CultureInfo.InvariantCulture, $"  {review.Repo}#{review.Number}{(review.Title is { Length: > 0 } title ? $" \"{title}\"" : "")}: {review.State.ToString().ToLowerInvariant()}{(review.Verdict is { } verdict ? $", verdict {verdict}" : "")}, head {CommitRefs.Short(review.Head)}, started {Stamp(review.StartedAt)}.");
        // Its verdict line and its findings' places, not the report and each finding's words (#1412): the fleet's summary names what waits
        // and where, not why.
        if (review.Report is { Length: > 0 } report && FirstLine(report) is { Length: > 0 } verdictLine)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"    Verdict: {Clip(verdictLine, MaxVerdict)}");
        }
        if (review.Findings.Length > 0)
        {
            var places = string.Join(", ", review.Findings.Take(MaxPlaces).Select(f => $"{f.Path}:{f.Line}"));
            var more = review.Findings.Length > MaxPlaces ? $" and {review.Findings.Length - MaxPlaces} more" : "";
            text.AppendLine(CultureInfo.InvariantCulture, $"    {Count(review.Findings.Length, "finding")}: {places}{more}.");
        }
    }

    // A report's first line that says something (a heading's words without its hashes): where a reviewer puts its verdict. The answers
    // to the earlier round's points (their heading and table rows) and the section headings are not a verdict: skipped, so a re-review
    // never reads 'Earlier points'. Empty when no prose line is left; the review's state and label already say passed or changes.
    private static string FirstLine(string report)
    {
        var inAnswers = false;
        foreach (var raw in report.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }
            var heading = line.TrimStart('#').Trim();
            if (line.StartsWith('#'))
            {
                inAnswers = heading.StartsWith(ReviewPoints.AnswerHeading, StringComparison.OrdinalIgnoreCase);
                if (inAnswers || SectionHeadings.Contains(heading, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }
                return heading;
            }
            if (inAnswers || line.StartsWith('|'))
            {
                continue;
            }
            return line;
        }
        return "";
    }

    private static readonly string[] SectionHeadings = ["Blocking", "Not blocking", "Human verification"];

    /// <summary>
    /// Closes every open card about a flight that has landed: the landing closes a flight's cards, so one still open is stale (c3651, about
    /// TIA2000's worker after TIA2000 had landed and merged). Run before a summary is made, which then has nothing of it to say. Returns how many.
    /// </summary>
    public static int CloseLandedCards(NodeState state)
    {
        var landed = state.Flights().Where(f => f.State == FlightState.Landed).Select(f => f.Code).ToList();
        var stale = state.Cards(openOnly: true).Where(c => c.Kind != Digest.Kind && landed.Any(code => About(c, code))).ToList();
        foreach (var card in stale)
        {
            state.CloseCardsAbout(card.Subject, "its flight has landed", card.Kind);
        }
        return stale.Count;
    }

    /// <summary>Whether <paramref name="card"/> is about flight <paramref name="code"/> or anything under it (a leg).</summary>
    private static bool About(CardRow card, string code)
    {
        var subject = Verbs.FlightTarget(code);
        return string.Equals(card.Subject, subject, StringComparison.OrdinalIgnoreCase) || card.Subject.StartsWith(subject + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static string Count(int n, string noun) => $"{n} {noun}{(n == 1 ? "" : "s")}";

    /// <summary><paramref name="text"/> on as few lines as it fits, cut at <paramref name="max"/> characters with an ellipsis.</summary>
    private static string Clip(string? text, int max)
    {
        var flat = string.Join(' ', (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return flat.Length <= max ? flat : flat[..max].TrimEnd() + " …";
    }
}

/// <summary>The fixed prompt of the summary's call: two sections, and how long the second may run.</summary>
public static class SummaryPrompt
{
    /// <summary>The words the fleet's <see cref="Where"/> may run to.</summary>
    public const int FleetWords = 160;

    /// <summary>The words one flight's <see cref="Where"/> may run to.</summary>
    public const int FlightWords = 120;

    /// <summary>The heading of what stays stuck unless the person acts.</summary>
    public const string Needs = "## Needs you";

    /// <summary>The heading of where things stand.</summary>
    public const string Where = "## Where it is";

    /// <summary>What an answer with nothing for the person says under <see cref="Needs"/>.</summary>
    public const string Nothing = "Nothing.";

    /// <summary>
    /// The heading of the section of open cards the call thinks are resolved: ids only, never shown as prose. The node takes them
    /// out of the answer (<see cref="StaleCardProposal"/>) and checks each fact itself before it closes a card (<see cref="StaleCards"/>).
    /// </summary>
    public const string Resolved = "## Resolved";

    /// <summary>What the <see cref="Resolved"/> section says when no card is.</summary>
    public const string NoneResolved = "None";

    /// <summary>
    /// The prompt about <paramref name="what"/> (<c>all 3 flights in play</c>, <c>the flight TIA1611</c>), the second section at most
    /// <paramref name="words"/> words, then the records. <paramref name="resolved"/> adds the third section; the records of several
    /// nodes leave it out, as a card's id is only one node's.
    /// </summary>
    public static string Build(string what, int words, string records, bool resolved = true) => $$"""
        You summarise flights of background coding workers for the person who runs them. Below are records
        about {{what}}, exactly as the node holds them. Answer in exactly this format and nothing else:

        {{Needs}}
        - One bullet per thing that stays stuck unless the person acts: a question only they can answer, a
          permission prompt, a card in the ring, a PR waiting for their merge, a leg that failed, a worker
          that stopped or waits. Each bullet is one plain sentence that names the flight (or leg) and says
          what the person should do, such as "Merge PIL784's PR #812" or "Tell PIL797's worker to carry on".
          If there is nothing, write the single word: Nothing. When the records open with "Gone stale", list
          those first, oldest first, each with how long it has waited and what to do.

        {{Where}}
        At most {{words.ToString(CultureInfo.InvariantCulture)}} words as a short list, one line per flight, the one that matters most first (what needs the
        person, then what is flying, then what is held or planned), each line saying in plain words what has
        been done or what is happening now. Quote commit hashes, test names and results only from the records;
        never invent them.

        {{Plain}}

        {{(resolved ? ResolvedSection : "")}}Records:

        {{records}}
        """;

    /// <summary>The words of the node's own bookkeeping the summary never says: the person reads the summary, not the node's counters.</summary>
    public static readonly string[] BannedWords =
    [
        "ticked", "stale bound", "redo N", "go-around N", "model and effort names (Opus, Sonnet, Haiku, high, medium)", "step counts (\"3 of 7 steps\")", "session names (\"se1-pil797-summary-plain\")",
    ];

    /// <summary>The rules every line of both sections follows, the same as the cards': plain words, what to do, nothing about what is over.</summary>
    public static readonly string Plain = $"""
        Rules for every line of both sections:
        - Plain words a person who did not watch the node would understand. Never use the node's internal words: {string.Join(", ", BannedWords)}.
          Say "restarted twice", not "go-around 2"; say "no worker is running", not "0 of 6 steps ticked".
        - Say what to do, not what the record says. Do not restate a card's title or its detail; one sentence is enough.
        - Say nothing about a flight that has landed, its legs, its workers or its PR. A landed flight needs no one, even if the
          records still show an open card about it: that card is stale, never a need.
        - Do not count flights, steps or cards. Do not repeat a line under both headings.
        """;

    private static readonly string ResolvedSection = $"""
        {Resolved}
        - One line per open card in the records whose cause is gone (its PR merged or closed, its checks green
          again, its conflict gone, its review given, its flight landed), written as its id alone, such as c12 or PIL1410c3,
          never a card that waits for the person's decision. The node checks each against what it holds before it
          closes anything. If there is none, write the single word: {NoneResolved}

        """;

    /// <summary>The prompt over the fleet's records.</summary>
    public static string Fleet(int flights, string records) => Build($"{flights.ToString(CultureInfo.InvariantCulture)} flight{(flights == 1 ? "" : "s")} in play and what else waits on the person", FleetWords, records);

    /// <summary>The prompt over the records of several nodes, each under its own heading: the second section names the node where it matters.</summary>
    public static string Nodes(int nodes, string records) => Build($"the flights in play on {nodes.ToString(CultureInfo.InvariantCulture)} nodes of a fleet and what else waits on the person, each node's records under its own heading; name the node where it matters", FleetWords, records, resolved: false);

    /// <summary>The prompt over one flight's records.</summary>
    public static string Flight(string code, string records) => Build($"the flight {code}", FlightWords, records);
}

/// <summary>What one call of the summary model answered, and what it used.</summary>
/// <param name="Text">The answer, markdown.</param>
/// <param name="Tokens">Its input, cache and output tokens added up.</param>
/// <param name="Cost">US dollars, as Claude Code reported it; null when it did not.</param>
public sealed record SummaryAnswer(string Text, long Tokens, double? Cost)
{
    /// <summary>The four token counts the answer's JSON gave (<see cref="Tokens"/> is their sum), kept so a caller that books them need not parse it again.</summary>
    public MessageUsage Usage { get; init; }

    /// <summary>
    /// Reads <c>claude -p --output-format json</c>'s one result object. Throws <see cref="InvalidOperationException"/>, saying why, when
    /// it is not one, or when it says it failed or answered nothing.
    /// </summary>
    public static SummaryAnswer Parse(string output)
    {
        JsonElement root;
        try
        {
            root = JsonDocument.Parse(output).RootElement;
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(Clip(output) is { Length: > 0 } said ? $"claude did not answer in JSON: {said}" : "claude printed nothing");
        }
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"claude did not answer in JSON: {Clip(output)}");
        }

        var result = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
        if (root.TryGetProperty("is_error", out var failed) && failed.ValueKind == JsonValueKind.True)
        {
            throw new InvalidOperationException($"claude failed: {Clip(result ?? output)}");
        }
        if (string.IsNullOrWhiteSpace(result))
        {
            throw new InvalidOperationException("claude answered nothing");
        }

        long tokens = 0;
        var counts = new long[4];
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            var keys = new[] { "input_tokens", "cache_creation_input_tokens", "cache_read_input_tokens", "output_tokens" };
            for (var i = 0; i < keys.Length; i++)
            {
                if (usage.TryGetProperty(keys[i], out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out var count))
                {
                    counts[i] = count;
                    tokens += count;
                }
            }
        }
        double? cost = root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetDouble(out var usd) ? usd : null;
        return new SummaryAnswer(result.Trim(), tokens, cost) { Usage = new MessageUsage(counts[0], counts[1], counts[2], counts[3]) };
    }

    /// <summary><paramref name="text"/> trimmed, cut at 300 characters and marked when it was.</summary>
    internal static string Clip(string text) => text.Trim() is { Length: > 300 } long300 ? long300[..300] + " …" : text.Trim();
}

/// <summary>The one call behind a summary: tests give it a fake, so no test runs <c>claude</c>.</summary>
public interface ISummaryModel
{
    /// <summary>Asks <paramref name="prompt"/> once. Throws, saying why in its message, when it could not be had.</summary>
    Task<SummaryAnswer> AskAsync(string prompt, CancellationToken cancellationToken);

    /// <summary>The model the call runs on now, as the spend ledger names it.</summary>
    string Model => "unknown";
}

/// <summary>
/// One <c>claude -p</c> on the summary's model (<see cref="RoleModels.SummaryModel"/>, Sonnet unless the settings say otherwise; read at each
/// call, so a set applies with no restart), as v1's <c>haiku()</c> ran it: no tools, no MCP servers, no saved session, none of the user's
/// settings, its prompt on standard input and its answer as JSON; in a folder of its own, so no project's <c>CLAUDE.md</c> is read.
/// </summary>
public sealed class ClaudeSummaryModel(string folder, RoleModels models) : ISummaryModel
{
    /// <summary>How long the call may take before it is given up.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(150);

    /// <summary>The arguments of a call on <paramref name="model"/>.</summary>
    public static IReadOnlyList<string> ArgumentsFor(string model) =>
    [
        "-p", "--model", model, "--tools", "", "--strict-mcp-config", "--no-session-persistence", "--restricted", "--output-format", "json",
    ];

    /// <summary>The arguments of the call as it runs now: on the model <see cref="RoleModels.SummaryModel"/> gives.</summary>
    public IReadOnlyList<string> Arguments => ArgumentsFor(models.SummaryModel);

    /// <inheritdoc />
    public string Model => models.SummaryModel;

    public async Task<SummaryAnswer> AskAsync(string prompt, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var run = await ClaudeCli.RunAsync(Arguments, prompt, folder, Timeout, cancellationToken);
        try
        {
            return SummaryAnswer.Parse(run.Output);
        }
        catch (InvalidOperationException) when (run.ExitCode != 0 && run.Error.Trim() is { Length: > 0 } error)
        {
            throw new InvalidOperationException($"claude exited {run.ExitCode}: {error}");
        }
    }
}

/// <summary>
/// The summary the node makes and keeps: <c>summarise node</c> for the flights in play, <c>summarise flight/&lt;code&gt;</c> for one.
/// It builds the records (<see cref="SummaryRecords"/>) from what the node holds, asks the model once under the fixed
/// <see cref="SummaryPrompt"/>, and keeps the answer per scope with its time, tokens and cost as a <see cref="SummaryRow"/>, on
/// the feed for every client. It runs when asked, and by itself only as <see cref="SummaryFollower"/> asks the one-off call; never twice at once for one scope.
/// </summary>
public sealed class Summaries(NodeState state, ISummaryModel model, TimeProvider time)
{
    /// <summary>The nodes this one holds a grant for, whose records <see cref="SummaryRow.FleetArgument"/> gathers; none when unset.</summary>
    public IFleet? Fleet { get; set; }

    /// <summary>The bounds past which work is stale (#736); the defaults unless the node wires its settings.</summary>
    public Func<StaleBounds> Bounds { get; set; } = () => new StaleBounds();

    /// <summary>This node's name in a fleet's records: its machine prefix.</summary>
    public string Machine { get; set; } = "this node";

    /// <summary>
    /// What the cards the call proposes as resolved are checked against (<see cref="StaleCards"/>); none when unset, and then no card
    /// is dismissed, as no cause can be read.
    /// </summary>
    public IGitHub? GitHub { get; set; }

    /// <summary>
    /// Where each call's usage is booked, so <c>pilot spend</c> shows what the summaries cost; none when unset, and then nothing is booked.
    /// A call that failed with no answer is not booked.
    /// </summary>
    public SpendLedger? Ledger { get; set; }

    /// <summary>The role the ledger books a summary call under.</summary>
    public const string Role = "summary-call";

    /// <summary>What a fleet with nothing in play says, with no call: there is nothing to summarise.</summary>
    public const string EmptyFleet = $"{SummaryPrompt.Needs}\n{SummaryPrompt.Nothing}\n\n{SummaryPrompt.Where}\nNo flights in play.";

    private readonly Lock _gate = new Lock();
    private string? _fleetMadeFrom;
    private readonly HashSet<string> _making = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Runs <c>summarise</c>; the model's call is off the state's lock, which the records and the kept row take for an instant each.</summary>
    public async Task<CommandResult> RunAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        string scope;
        if (command.Target == Verbs.NodeTarget)
        {
            scope = (command.Args ?? []).Contains(SummaryRow.FleetArgument, StringComparer.OrdinalIgnoreCase) ? SummaryRow.AllNodesScope : SummaryRow.FleetScope;
        }
        else if (command.Target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal) && command.Target[Verbs.FlightTargetPrefix.Length..] is { Length: > 0 } code && !code.Contains('/'))
        {
            if (state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)) is not { } flight)
            {
                return state.Complete(command, $"There is no flight {code}");
            }
            scope = flight.Code;
        }
        else
        {
            return state.Complete(command, $"summarise takes the target {Verbs.NodeTarget} or {Verbs.FlightTargetPrefix}<code>, not {command.Target}");
        }

        var (row, error) = await MakeAsync(scope, cancellationToken);
        return state.Complete(command, error, made: row?.Markdown);
    }

    /// <summary>
    /// Runs <c>records</c>: what the node holds of its flights in play (target <c>node</c>) or of one flight, as the plain records a
    /// summary is made from, in the result's <c>Made</c>; nothing when it holds none. No call, nothing kept.
    /// </summary>
    public CommandResult Records(CommandRequest command)
    {
        var now = time.GetUtcNow();
        if (command.Target == Verbs.NodeTarget)
        {
            return state.Complete(command, null, made: SummaryRecords.Fleet(state, now, Bounds()));
        }
        if (command.Target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal) && command.Target[Verbs.FlightTargetPrefix.Length..] is { Length: > 0 } code && !code.Contains('/'))
        {
            return SummaryRecords.Flight(state, code, now) is { } records
                ? state.Complete(command, null, made: records)
                : state.Complete(command, $"There is no flight {code}");
        }
        return state.Complete(command, $"records takes the target {Verbs.NodeTarget} or {Verbs.FlightTargetPrefix}<code>, not {command.Target}");
    }

    /// <summary>
    /// The records of this node and of each node it holds a grant for, each under its own heading, fetched with <c>records node</c>
    /// from the node itself; a node that cannot be reached, or refuses, is a line saying so, never a guess. Null when no node has
    /// anything in play and none was missed.
    /// </summary>
    private async Task<(string? Records, int Nodes)> GatherAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var peers = (Fleet?.Peers() ?? []).Where(p => p.HasGrant).ToList();
        var fetched = await Task.WhenAll(peers.Select(p => FetchAsync(p, cancellationToken)));
        var text = new StringBuilder();
        var nodes = 0;
        var missed = false;
        if (SummaryRecords.Fleet(state, now, Bounds()) is { } own)
        {
            nodes++;
            text.AppendLine(CultureInfo.InvariantCulture, $"=== Node {Machine} (this node) ===").AppendLine(own).AppendLine();
        }
        foreach (var (name, records, why) in fetched.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (why is not null)
            {
                missed = true;
                text.AppendLine(CultureInfo.InvariantCulture, $"=== Node {name} ===").AppendLine(why).AppendLine();
            }
            else if (records is { Length: > 0 })
            {
                nodes++;
                text.AppendLine(CultureInfo.InvariantCulture, $"=== Node {name} ===").AppendLine(records).AppendLine();
            }
        }
        return nodes == 0 && !missed ? (null, 0) : (text.ToString().TrimEnd(), Math.Max(nodes, 1));
    }

    private static async Task<(string Name, string? Records, string? Why)> FetchAsync(IFleetPeer peer, CancellationToken cancellationToken)
    {
        var name = peer.Name;
        try
        {
            var info = await peer.NodeAsync(cancellationToken);
            name = info.MachinePrefix.Length > 0 ? info.MachinePrefix : peer.Name;
            var result = await peer.SendAsync(new CommandRequest { Verb = Verbs.Records, Target = Verbs.NodeTarget, Who = "summary" }, cancellationToken);
            return result.Ok
                ? (name, result.Made, null)
                : (name, null, $"This node's records could not be had: it refused ({result.Error ?? "no reason given"}).");
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TimeoutException or System.Net.WebSockets.WebSocketException)
        {
            return (name, null, $"This node's records could not be had: it could not be reached ({e.Message}).");
        }
    }

    /// <summary>Whether the summary of <paramref name="scope"/> is being made right now.</summary>
    public bool IsMaking(string scope)
    {
        lock (_gate)
        {
            return _making.Contains(scope);
        }
    }

    /// <summary>
    /// The fingerprint (<see cref="SummaryRecords.Fingerprint"/>) of what the kept fleet summary was made of; null when none was made
    /// since the node started, which counts as different from any state.
    /// </summary>
    public string? FleetMadeFrom
    {
        get
        {
            lock (_gate)
            {
                return _fleetMadeFrom;
            }
        }
    }

    /// <summary>
    /// Makes the summary of <paramref name="scope"/> (<see cref="SummaryRow.FleetScope"/>, <see cref="SummaryRow.AllNodesScope"/> or a flight's code) and keeps it. A fleet
    /// with nothing in play is answered without a call, at no cost. The row, or why there is none. Every scope asks the one-off call
    /// (<see cref="ISummaryModel.AskAsync"/>), never the watchtower (#1412).
    /// </summary>
    public async Task<(SummaryRow? Row, string? Error)> MakeAsync(string scope, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_making.Add(scope))
            {
                return (null, scope is SummaryRow.FleetScope or SummaryRow.AllNodesScope ? "The fleet is being summarised already" : $"{scope} is being summarised already");
            }
        }

        try
        {
            var now = time.GetUtcNow();
            string prompt;
            string? fingerprint = null;
            if (scope == SummaryRow.FleetScope)
            {
                // A card left open about a landed flight is stale: closed first, so neither the records nor the person sees it.
                SummaryRecords.CloseLandedCards(state);
                // Taken before the records, so a change made while the call runs differs from it and is followed by the next ask.
                var madeFrom = SummaryRecords.Fingerprint(state, Bounds());
                var records = SummaryRecords.Fleet(state, now, Bounds());
                if (records is null)
                {
                    return (Keep(scope, EmptyFleet, tokens: 0, cost: null, madeFrom), null);
                }
                fingerprint = madeFrom;
                prompt = SummaryPrompt.Fleet(state.Flights().Count(f => f.State != FlightState.Landed), records);
            }
            else if (scope == SummaryRow.AllNodesScope)
            {
                var (records, nodes) = await GatherAsync(now, cancellationToken);
                if (records is null)
                {
                    return (Keep(scope, EmptyFleet, tokens: 0, cost: null), null);
                }
                prompt = SummaryPrompt.Nodes(nodes, records);
            }
            else
            {
                var records = SummaryRecords.Flight(state, scope, now);
                if (records is null)
                {
                    return (null, $"There is no flight {scope}");
                }
                prompt = SummaryPrompt.Flight(scope, records);
            }

            SummaryAnswer answer;
            try
            {
                answer = await model.AskAsync(prompt, cancellationToken);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or TimeoutException or System.ComponentModel.Win32Exception)
            {
                return (null, $"{FailurePrefix}{e.Message}");
            }
            Book(scope, answer);
            // The ids of resolved cards are never part of what is shown: the node takes them out, kept or not.
            var (prose, resolved) = StaleCardProposal.Split(answer.Text);
            var row = Keep(scope, prose, answer.Tokens, answer.Cost, fingerprint);
            if (GitHub is { } github && scope != SummaryRow.AllNodesScope && resolved.Count > 0)
            {
                await new StaleCards(state, github).DismissAsync(resolved, scope == SummaryRow.FleetScope ? null : Verbs.FlightTarget(scope), cancellationToken);
            }
            return (row, null);
        }
        finally
        {
            lock (_gate)
            {
                _making.Remove(scope);
            }
        }
    }

    private void Book(string scope, SummaryAnswer answer)
    {
        if (Ledger is not { } ledger)
        {
            return;
        }
        var flight = scope is SummaryRow.FleetScope or SummaryRow.AllNodesScope ? null : scope;
        var id = $"summary-{(scope == SummaryRow.FleetScope ? "fleet" : scope == SummaryRow.AllNodesScope ? "nodes" : scope)}";
        ledger.Record(id, id, new SessionRoleInfo(SessionRole.AdHoc, flight, null, null), Role, 0,
            [new SpendMessage($"{id}-{Guid.NewGuid():N}", answer.Usage, null, model.Model, null)], time.GetUtcNow());
    }

    /// <summary>How the error of a failed summary call begins; the follower drops it when it says why it is not following.</summary>
    public const string FailurePrefix = "The summary could not be made: ";

    private SummaryRow Keep(string scope, string markdown, long tokens, double? cost, string? madeFrom = null)
    {
        var row = new SummaryRow { Scope = scope, Markdown = markdown, MadeAt = time.GetUtcNow(), Tokens = tokens, Cost = cost };
        if (madeFrom is not null)
        {
            lock (_gate)
            {
                _fleetMadeFrom = madeFrom;
            }
        }
        state.PutSummary(row);
        return row;
    }
}
