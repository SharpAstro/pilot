using Pilot.Contracts;

namespace Pilot.Node;

// The words a ring on card/<id> puts on that card (PIL1290), and how a rewrite of its detail keeps them.
public sealed partial class NodeState
{
    /// <summary>What <see cref="PutWordsOnCard"/> did: the words went on, nothing changed (the same words again), or the card is not open.</summary>
    internal enum RungWordsResult { Put, Unchanged, Closed }

    /// <summary>Puts a ring's words on card <paramref name="id"/> (one paragraph per sender), moving it to <paramref name="bin"/> when given. Closed when the card is not open, as when it closed after the caller looked.</summary>
    internal RungWordsResult PutWordsOnCard(string id, string who, string title, string detail, CardBin? bin)
    {
        lock (_gate)
        {
            if (!_cards.TryGetValue(id, out var card) || card.State != CardState.Open)
            {
                return RungWordsResult.Closed;
            }
            var merged = WithRungWords(card.Detail, who, title, detail);
            return UpdateCard(id, card.Title, merged, card.Choices, card.Link, bin: bin) ? RungWordsResult.Put : RungWordsResult.Unchanged;
        }
    }

    /// <summary>The longest a ring's words on a card may be (PIL1290): a raise on card/&lt;id&gt; is a nudge, not a report.</summary>
    internal const int RungWordsCap = 600;

    // A paragraph a ring on card/<id> put on a card: "From <who>: <title>. <detail>".
    [System.Text.RegularExpressions.GeneratedRegex(@"^From [^\s:]+: ")]
    private static partial System.Text.RegularExpressions.Regex RungWordsLead();

    private const string ParagraphBreak = "\n\n";

    private static IEnumerable<string> Paragraphs(string? detail) =>
        string.IsNullOrWhiteSpace(detail) ? [] : detail.Split(ParagraphBreak, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// PIL1290: <paramref name="detail"/> with <paramref name="who"/>'s words from a ring on the card in place of any they said before, so
    /// rings from one sender keep one paragraph on the card rather than piling up; the words are cut to <see cref="RungWordsCap"/>.
    /// </summary>
    internal static string WithRungWords(string? detail, string who, string title, string said)
    {
        var words = $"From {who}: {title}." + (said.Length > 0 ? " " + said : "");
        if (words.Length > RungWordsCap)
        {
            words = words[..(RungWordsCap - 3)].TrimEnd() + "...";
        }
        var kept = Paragraphs(detail).Where(p => !p.StartsWith($"From {who}: ", StringComparison.Ordinal));
        return string.Join(ParagraphBreak, kept.Append(words));
    }

    // A rewrite of a card's detail that carries none of the ring words the card holds keeps them, after its own text.
    private static string? KeepRungWords(string? before, string? after)
    {
        var rung = Paragraphs(before).Where(p => RungWordsLead().IsMatch(p)).ToList();
        if (rung.Count == 0 || Paragraphs(after).Any(p => RungWordsLead().IsMatch(p)))
        {
            return after;
        }
        var rungText = string.Join(ParagraphBreak, rung);
        return string.IsNullOrWhiteSpace(after) ? rungText : after.TrimEnd() + ParagraphBreak + rungText;
    }
}
