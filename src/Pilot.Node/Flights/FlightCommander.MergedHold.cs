using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class FlightCommander
{
    /// <summary>The kind of the Ring card raised when a flight is still held on a flight that GitHub says is done (#818).</summary>
    public const string MergedHoldKind = "merged-hold";

    /// <summary>How long a flight must have been held on a flight before GitHub is asked whether that flight is done (#818).</summary>
    public static readonly TimeSpan MergedHoldAfter = TimeSpan.FromHours(2);

    /// <summary>
    /// How long, in time the machine was awake, a flight must stay held after GitHub first says its wait is done before the card rings
    /// (#2139). The landing that lifts the hold is still on its way then: 26 merges of 2026-12-24/25 landed 13 to 140 s after the merge
    /// (median about 50 s), and a queued PR is read every minute, stretched to 4 when the GitHub budget is very low
    /// (<c>PrPollSchedule.QueuedWait</c>, <c>GhBudget.Stretch</c>), plus the 30 s look.
    /// </summary>
    public static readonly TimeSpan MergedHoldGrace = TimeSpan.FromMinutes(5);

    /// <summary>
    /// When the sweep first saw a local connection, by (held flight, waited-for flight). A local connection records no time of its own, so
    /// its age is counted from this look, in memory; a peer wait has its own <see cref="PeerConnection.Since"/>. Lost on a restart, which only delays the card.
    /// </summary>
    private readonly ConcurrentDictionary<(string Held, string On), DateTimeOffset> _localSeen = new();

    /// <summary>How long a wait past <see cref="MergedHoldAfter"/> that GitHub says is not done goes before GitHub is asked again (the review of #975).</summary>
    public static readonly TimeSpan MergedHoldRecheck = TimeSpan.FromMinutes(10);

    /// <summary>When GitHub last said a wait past the bound was not done, by (held flight, waited-for flight); in memory, as <see cref="_localSeen"/>.</summary>
    private readonly ConcurrentDictionary<(string Held, string On), DateTimeOffset> _mergedAsked = new();

    /// <summary>When GitHub first said a wait past the bound was done, by (held flight, waited-for flight), for <see cref="MergedHoldGrace"/>; in memory, as <see cref="_localSeen"/>.</summary>
    private readonly ConcurrentDictionary<(string Held, string On), DateTimeOffset> _mergedDone = new();

    /// <summary>
    /// The backstop of #818: a flight held more than <see cref="MergedHoldAfter"/> on a flight (of this node or another) whose PR merged or
    /// whose issue closed on GitHub, and still held <see cref="MergedHoldGrace"/> after GitHub first said so, rings one card for the held flight, with a line per such wait naming both
    /// flights, how long, and the disconnect that lifts it. GitHub is asked off the lock for each wait past the bound that has no line on the
    /// card yet, at most once in <see cref="MergedHoldRecheck"/> while it says the wait is not done; once it says done, again when the grace is over. A read that fails counts as not done for that pacing, but leaves the grace as it was. A line goes once its wait is gone, and the card with its last line.
    /// </summary>
    internal async Task RingMergedHoldsAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var flights = state.Flights();
        var byCode = flights.ToDictionary(f => f.Code, StringComparer.OrdinalIgnoreCase);
        var live = new HashSet<(string, string)>();
        var slept = state.Slept();

        foreach (var held in flights.Where(f => f.State == FlightState.Held))
        {
            var waits = new List<(string On, DateTimeOffset Since, PeerConnection Wait, FlightRow? Row)>();
            foreach (var on in held.Connections)
            {
                var since = _localSeen.GetOrAdd((held.Code, on), now);
                byCode.TryGetValue(on, out var row);
                waits.Add((on, since, new PeerConnection { Code = on, Node = Machine, Since = since, Branch = row?.Branch, PullRequest = row?.PullRequest, Issue = row?.Issue }, row));
            }
            waits.AddRange(held.PeerConnections.Select(w => (w.Code, w.Since, w, (FlightRow?)null)));

            var fresh = new List<string>();
            foreach (var (on, since, wait, row) in waits)
            {
                live.Add((held.Code, on));
                var age = now - since;
                // A line on the card for another wait of the same flight is no answer for this one.
                if (age <= MergedHoldAfter || HasMergedHoldCard(held.Code, on)
                    || (_mergedAsked.TryGetValue((held.Code, on), out var last) && now - last < MergedHoldRecheck)
                    || (_mergedDone.TryGetValue((held.Code, on), out var done) && AwakeTime.Between(done, now, slept) < MergedHoldGrace))
                {
                    continue;
                }
                // Both kinds are asked in the waited-for flight's own repo (#1978): a local connection by its row, a peer wait by its recorded repo.
                var askIn = row is { RepoPath.Length: > 0 } ? row.RepoPath : WaitRepoPath(held, wait);
                var (ended, asked, pr) = await GitHubSaysAsync(askIn, wait, cancellationToken);
                if (!ended)
                {
                    // Only an answer that says not done ends the grace: a failed read is no answer, and keeps what it has run (#2139).
                    if (asked)
                    {
                        _mergedDone.TryRemove((held.Code, on), out _);
                    }
                    _mergedAsked[(held.Code, on)] = now;
                    continue;
                }
                _mergedAsked.TryRemove((held.Code, on), out _);
                // The first answer that says done only starts the grace: the landing that lifts the hold may be seconds away (#2139).
                if (_mergedDone.TryAdd((held.Code, on), now))
                {
                    continue;
                }
                var where = RepoWords(held, row?.Repo ?? wait.Repo ?? held.RepoFollowUps.FirstOrDefault(u => string.Equals(u.Flight, on, StringComparison.OrdinalIgnoreCase))?.Repo, askIn ?? held.RepoPath);
                var what = pr.EndsWith(" is merged", StringComparison.Ordinal) ? $"PR {where}{pr["its PR ".Length..^" is merged".Length]} merged" : $"issue {where}#{wait.Issue} closed";
                fresh.Add(HoldLine(held.Code, on, what, age));
            }
            if (fresh.Count > 0)
            {
                var kept = OpenHoldCard(held.Code) is { } old ? HoldLines(old).ToList() : [];
                RaiseHoldCard(held.Code, [.. kept, .. fresh]);
            }
        }

        foreach (var key in _localSeen.Keys.Where(k => !live.Contains(k)))
        {
            _localSeen.TryRemove(key, out _);
        }
        foreach (var key in _mergedAsked.Keys.Where(k => !live.Contains(k)))
        {
            _mergedAsked.TryRemove(key, out _);
        }
        foreach (var key in _mergedDone.Keys.Where(k => !live.Contains(k)))
        {
            _mergedDone.TryRemove(key, out _);
        }
        // One card per held flight: a lift of one wait drops its line, and a lift of the last closes the card.
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind == MergedHoldKind))
        {
            var lines = HoldLines(card).ToList();
            var still = lines.Where(l => live.Any(k => LineIsFor(l, k.Item1, k.Item2))).ToList();
            if (still.Count == lines.Count)
            {
                continue;
            }
            state.CloseCardsAbout(card.Subject, "the hold lifted", MergedHoldKind);
            if (still.Count > 0)
            {
                RaiseHoldCard(card.Subject["flight/".Length..], still);
            }
        }
    }

    /// <summary>
    /// The <c>owner/name</c> prefix a hold line puts before a number when the waited-for flight is of another repo than the held one; empty for the
    /// same repo, so its wording stays as it was (#1978). The name is the clone's origin, else the flight's repo folder name.
    /// </summary>
    private static string RepoWords(FlightRow held, string? repo, string askedIn)
    {
        if (repo is null || string.Equals(Path.TrimEndingDirectorySeparator(askedIn), Path.TrimEndingDirectorySeparator(held.RepoPath), StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }
        return RepoCatalog.GitHubOf(Path.Combine(askedIn, ".git")) ?? repo;
    }

    private static string HoldLine(string held, string on, string what, TimeSpan age) =>
        $"{held} has been held {(int)age.TotalHours} h {age.Minutes:00} m on {on}, whose {what}. GitHub says {on} is done, yet the hold stayed after the sweep. Lift it with: {DisconnectCommand}{held} {on}";

    private const string DisconnectCommand = "mcp__pilot__flight_disconnect ";
    /// <summary>The wording the previous release stored on a merged-hold card; still read back so such a card closes by itself.</summary>
    private const string LegacyDisconnectCommand = "pilot flight disconnect ";

    /// <summary>
    /// The card's hold lines: those that end with a disconnect command. Any other line a card's detail comes to carry (an owner hold's note)
    /// is not one, so it is neither kept when the card is remade nor parsed for a flight (the review of #975).
    /// </summary>
    private static IEnumerable<string> HoldLines(CardRow card) =>
        (card.Detail ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => OnOf(l) is not null);

    /// <summary>The waited-for flight of a hold line: the last word of the disconnect command it ends with; null for any other line.</summary>
    private static string? OnOf(string line)
    {
        foreach (var command in (ReadOnlySpan<string>)[DisconnectCommand, LegacyDisconnectCommand])
        {
            var at = line.LastIndexOf(command, StringComparison.OrdinalIgnoreCase);
            if (at >= 0 && line[(at + command.Length)..].Split(' ', StringSplitOptions.RemoveEmptyEntries) is [_, var on])
            {
                return on;
            }
        }
        return null;
    }

    private CardRow? OpenHoldCard(string held) =>
        state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == MergedHoldKind && string.Equals(c.Subject, Verbs.FlightTarget(held), StringComparison.OrdinalIgnoreCase));

    /// <summary>Closes the held flight's card, if any, and raises it again with these lines: its title is the one line, or a count of them.</summary>
    private void RaiseHoldCard(string held, List<string> lines)
    {
        state.CloseCardsAbout(Verbs.FlightTarget(held), "the card was remade", MergedHoldKind);
        // The waited-for flight is read from the disconnect command the line ends with, not from its wording (the review of #975).
        var ons = lines.Select(l => OnOf(l)).OfType<string>().ToList();
        var title = lines.Count == 1
            ? lines[0][..lines[0].IndexOf(". ", StringComparison.Ordinal)]
            : $"{held} is held on {lines.Count} flights that are done";
        state.RaiseCard(CardBin.Ring, MergedHoldKind, Verbs.FlightTarget(held), title, string.Join('\n', lines),
            [.. ons.Select(on => new CardChoice { Label = $"Disconnect {held} from {on}", Verb = Verbs.Disconnect, Target = Verbs.FlightTarget(held), Args = [on] })],
            cause: $"{held}>{string.Join(',', ons)}");
    }

    private bool HasMergedHoldCard(string held, string on) =>
        state.Cards(openOnly: true).Any(c => c.Kind == MergedHoldKind && HoldCardIsFor(c, held, on));

    /// <summary>A card is for a pair when one of its lines ends with that pair's disconnect command (the suffix of its detail text).</summary>
    private static bool HoldCardIsFor(CardRow card, string held, string on) =>
        string.Equals(card.Subject, Verbs.FlightTarget(held), StringComparison.OrdinalIgnoreCase)
        && HoldLines(card).Any(l => LineIsFor(l, held, on));

    private static bool LineIsFor(string line, string held, string on) =>
        line.EndsWith($"{DisconnectCommand}{held} {on}", StringComparison.OrdinalIgnoreCase)
        || line.EndsWith($"{LegacyDisconnectCommand}{held} {on}", StringComparison.OrdinalIgnoreCase);
}
