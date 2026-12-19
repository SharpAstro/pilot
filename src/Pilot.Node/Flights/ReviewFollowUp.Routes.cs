using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>What the node does with a point at its end (pilot #1226): the points to read, pure.</summary>
public static partial class ReviewFollowUp
{
    /// <summary>A point the node makes itself: the PR body, title or label, with what the answer said to do.</summary>
    public sealed record NodesOwnPoint(string Key, string Text, string Detail);

    /// <summary>
    /// The points answered "node's own", by a round's table or a finished review-notes leg's report, latest answer winning.
    /// Pure: the node makes each (<see cref="DeferredRoutes"/>), and files nothing for it.
    /// </summary>
    public static IReadOnlyList<NodesOwnPoint> NodesOwn(IReadOnlyList<ReviewRound>? rounds, IEnumerable<string?>? legReports = null)
    {
        if (rounds is not { Count: > 0 })
        {
            return [];
        }
        var points = ReviewPoints.WithLeft(rounds).ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var latest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var answer in rounds.OrderBy(r => r.Round).SelectMany(r => r.Answers ?? []))
        {
            if (answer.Answer is "node's own")
            {
                latest[answer.Id] = answer.Detail ?? "";
            }
            else
            {
                latest.Remove(answer.Id);
            }
        }
        foreach (var reply in (legReports ?? []).OfType<string>().Where(r => !string.IsNullOrWhiteSpace(r)).SelectMany(r => ReviewPoints.ParseAnswers(r)))
        {
            // A later round's own "node's own" answer is what the first loop kept: a leg reply must not remove it.
            if (points.TryGetValue(reply.Id, out var later) && LaterAnswer(rounds, later) is "node's own")
            {
                continue;
            }
            if (reply.Answer == ReviewPoints.Answer.NodesOwn && !(points.TryGetValue(reply.Id, out var own) && EndedByLaterRound(rounds, own)))
            {
                latest[reply.Id] = reply.Detail ?? "";
            }
            else
            {
                latest.Remove(reply.Id);
            }
        }
        return [.. latest.Where(l => points.ContainsKey(l.Key) && !IsSettledText(points[l.Key].Text))
            .OrderBy(l => points[l.Key].Round).ThenBy(l => points[l.Key].Index)
            .Select(l => new NodesOwnPoint(l.Key, points[l.Key].Text, l.Value))];
    }

    /// <summary>
    /// The points a finished review-notes leg's report deferred with one of the three reasons: not in a round's table, so
    /// <see cref="Read"/> does not see them, and as much a follow-up as a table's. Pure.
    /// </summary>
    public static IReadOnlyList<Item> LegDeferred(IReadOnlyList<ReviewRound>? rounds, IEnumerable<string?>? legReports)
    {
        if (rounds is not { Count: > 0 })
        {
            return [];
        }
        var points = ReviewPoints.WithLeft(rounds).ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var items = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
        foreach (var reply in (legReports ?? []).OfType<string>().Where(r => !string.IsNullOrWhiteSpace(r)).SelectMany(r => ReviewPoints.ParseAnswers(r)))
        {
            if (reply.Answer == ReviewPoints.Answer.Deferred && reply.Reason is { } reason && points.TryGetValue(reply.Id, out var point) && !IsSettledText(point.Text)
                && !EndedByLaterRound(rounds, point))
            {
                var why = $"deferred, {ReviewPoints.Words(reason)}{(string.IsNullOrWhiteSpace(reply.Detail) ? "" : ": " + reply.Detail)}";
                items[reply.Id] = new Item(point.Id, point.Text, why, SettleFor("the decision or change the reason names", point.Text, reply.Detail ?? "")) { Kind = reason };
            }
            else
            {
                items.Remove(reply.Id);
            }
        }
        return [.. items.Values];
    }

    /// <summary>
    /// Whether a round after the one that raised <paramref name="point"/> ended it, as its latest answer there: addressed, not work or
    /// node's own. A leg report answering R(k).m was written after round k, so an answer from a round numbered above k is later and
    /// wins over it (pilot #1976, PDF662). The answers the node writes into the point's own round do not count; a deferred answer
    /// is <see cref="Read"/>'s item, not an end.
    /// </summary>
    private static bool EndedByLaterRound(IReadOnlyList<ReviewRound> rounds, ReviewPoints.Point point)
        => LaterAnswer(rounds, point) is "addressed" or "not work" or "node's own";

    /// <summary>The latest answer a round after the point's own gave it, or null.</summary>
    private static string? LaterAnswer(IReadOnlyList<ReviewRound> rounds, ReviewPoints.Point point)
    {
        string? latest = null;
        foreach (var answer in rounds.Where(r => r.Round > point.Round).OrderBy(r => r.Round).SelectMany(r => r.Answers ?? []))
        {
            if (string.Equals(answer.Id, point.Id, StringComparison.OrdinalIgnoreCase))
            {
                latest = answer.Answer;
            }
        }
        return latest;
    }

    /// <summary>
    /// The repo a point deferred to "another repo" names, read from the answer's why only (the finding's text mentions paths and
    /// phrases like <c>and/or</c>, which are not repos). An explicit <c>owner/name</c> with a known org or a capitalised owner comes
    /// first, in the order the text gives them, so <c>src/Pilot.Node</c>, <c>and/or</c> and <c>px/em</c> are not repos. Only then a bare
    /// word that is an exact sibling clone's folder name (<paramref name="isSibling"/>). A bare sibling in the finding's text is the
    /// last resort. In both bare passes a word that is either half of an owner/name in that text is skipped, filtered or not: a why
    /// like <c>SharpAstro/DIR.Lib (fork DrawboardLtd/DeviceIndependentRenderingLibrary)</c> names the fork's folder, which is beside
    /// the flight but has issues disabled, and must not win over the explicit repo (PDF556, pilot #1783). Null when it names none, so
    /// the point is not filed on a guess. A repo name may start with one dot (<c>SharpAstro/.github</c>, pilot #1963); an owner never
    /// holds a dot. The first word of a backticked command line (<c>`pilot follow-up ...`</c>) is a command, not a sibling folder.
    /// </summary>
    public static string? TargetRepo(Item item, Func<string, bool> isSibling)
    {
        var why = item.Why ?? "";
        // First an owner/name that is explicit for real: a known org, or a capitalised owner whose name is a sibling clone's
        // folder (DrawboardLtd/DeviceIndependentRenderingLibrary). A lowercase owner with a sibling name (src/Pilot.Node) is a path.
        var explicitRepo = OwnerNames(why).FirstOrDefault(o => KnownOrgs.Contains(o.Owner) || (o.Owner.Any(char.IsUpper) && isSibling(o.Name)));
        if (explicitRepo != default)
        {
            return $"{explicitRepo.Owner}/{explicitRepo.Name}";
        }
        // Then a bare sibling, then the capitalised-owner guess (Folder/Sub paths inside a sibling would otherwise win).
        if (BareSibling(why, isSibling) is { } bare)
        {
            return bare;
        }
        var guess = OwnerNames(why).FirstOrDefault(o => o.Owner.Any(char.IsUpper));
        if (guess != default)
        {
            return $"{guess.Owner}/{guess.Name}";
        }
        return BareSibling(item.Found ?? "", isSibling);
    }

    /// <summary>
    /// The owner/name candidates of a text, in order. GitHub owners cannot contain a dot, so <c>DIR.Lib/Inspector</c> is none. A name may
    /// start with one dot followed by a letter or digit (<c>.github</c>, pilot #1963); a lone <c>.</c> or <c>..</c> is no name.
    /// </summary>
    private static IEnumerable<(string Owner, string Name)> OwnerNames(string text)
    {
        foreach (Match m in OwnerSlashName().Matches(text))
        {
            var owner = m.Groups[1].Value;
            var name = m.Groups[2].Value.TrimEnd('.');
            if (!owner.Contains('.') && !FileLike().IsMatch(name))
            {
                yield return (owner, name);
            }
        }
    }

    private static string? BareSibling(string text, Func<string, bool> isSibling)
    {
        // The halves of the owner/name candidates only, so a dotted first segment (DIR.Lib/Inspector) is no owner half.
        var halves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (owner, name) in OwnerNames(text))
        {
            halves.Add(owner);
            halves.Add(name);
        }
        // A command line in backticks (`pilot follow-up SharpAstro/.github --issue 32`): its first word is the command, never a sibling.
        var commands = new HashSet<int>();
        // Spans are paired left to right first (each backtick used once), so a closing backtick never opens a match.
        foreach (Match span in CodeSpan().Matches(text))
        {
            var first = CommandWord().Match(span.Value, 1);
            if (first.Success)
            {
                commands.Add(span.Index + first.Groups[1].Index);
            }
        }
        foreach (Match m in Word().Matches(text))
        {
            if (commands.Contains(m.Index))
            {
                continue;
            }
            var word = m.Value.TrimEnd('.');
            if (!halves.Contains(word) && isSibling(word))
            {
                return word;
            }
        }
        return null;
    }

    /// <summary>Whether a name is a sibling clone's folder beside <paramref name="repoPath"/>, the org root's other repos.</summary>
    public static Func<string, bool> SiblingsOf(string repoPath)
    {
        var org = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(repoPath)) ?? "";
        return name => name.Length > 0 && Directory.Exists(Path.Combine(org, name));
    }

    private static readonly HashSet<string> KnownOrgs = new(["SharpAstro", "sebgod"], StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"(?<![\w/.\-])([A-Za-z0-9][\w.\-]*)/(\.?[A-Za-z0-9][\w.\-]*)(?![\w/.\-]*(?:/|:\d))")]
    private static partial Regex OwnerSlashName();

    [GeneratedRegex(@"`[^`]*`")]
    private static partial Regex CodeSpan();

    [GeneratedRegex(@"\G\s*([A-Za-z0-9][\w.\-]*)\s")]
    private static partial Regex CommandWord();

    [GeneratedRegex(@"\.(?:cs|md|csproj|slnx|props|yaml|yml|json|ps1|sh|py|js|ts|txt|xml|html|css)$", RegexOptions.IgnoreCase)]
    private static partial Regex FileLike();

    [GeneratedRegex(@"[A-Za-z0-9][\w.\-]*[A-Za-z0-9]")]
    private static partial Regex Word();
}
