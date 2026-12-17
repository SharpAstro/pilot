using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Pilot.Contracts;

/// <summary>
/// One card of a <see cref="CardNotice"/>: what the node said of it. Detail is what followed the title in parentheses (the card's summary since
/// #1441, its whole detail before), null when there was none; choices are their labels, in order; Kind is null on a line written before #1441.
/// </summary>
public sealed record CardNoticeCard(string Id, string Bin, string Subject, string Title, string? Detail, string[] Choices, string? Kind = null, bool Push = false);

/// <summary>A node's message about cards it opened, read back: the header line, each card, and the trailing instruction (null when absent).</summary>
public sealed record CardNoticeMessage(string Header, CardNoticeCard[] Cards, string? Instruction);

/// <summary>
/// The message the node says to the watchtower when cards open ("A card opened:" or "N cards opened:", one line per card, then what
/// to do), in one place: the node writes it with <see cref="Compose"/> and a client reads it back with <see cref="TryParse"/> to show
/// each card as a quote. A card's line is <c>- id [bin, kind] about subject: title (summary). Choices: 1 label, 2 label.</c>; the summary
/// and the choices are left out when there are none. A title ending in a parenthesis and no summary is written with an empty <c>()</c>
/// after it, so the parse never takes the title's own parenthesis for the summary.
/// <para>
/// A card is told by its summary, never its detail, and its line is at most <see cref="MaxLine"/> characters (#1441): the line used to carry the
/// whole detail, and a digest card cost the watchtower about 4,000 characters of input whether or not it acted on it. The detail is read on
/// demand with <c>pilot cards</c>, as the instruction says; a card with no summary (the digest is one) is told by its title alone.
/// </para>
/// </summary>
public static partial class CardNotice
{
    /// <summary>The sentence under the cards.</summary>
    public const string Instruction = "These are yours to see through: act on each (resolve a conflict, make a review's small fixes, redo a leg only for real work); `pilot cards` has each one whole.";

    /// <summary>The most one card's line holds, characters (#1441).</summary>
    public const int MaxLine = 300;

    // The most of a title a line keeps, and the least room worth giving a summary: below it the line is the title alone.
    private const int MaxTitle = 120;
    private const int MinSummary = 24;

    /// <summary>The header line for <paramref name="count"/> cards.</summary>
    public static string Header(int count) => count == 1 ? "A card opened:" : $"{count} cards opened:";

    /// <summary>The whole message for <paramref name="cards"/>.</summary>
    public static string Compose(IReadOnlyList<CardRow> cards, Func<CardRow, bool>? push = null) =>
        Header(cards.Count) + "\n" + string.Join("\n", cards.Select(c => Line(c, push?.Invoke(c) == true))) + "\n" + Instruction;

    /// <summary>The word after the kind in a card's brackets that tells the watchtower to push the card to the person's phone (#1861).</summary>
    public const string PushMark = "push";

    /// <summary>One card as the watchtower reads it: its id, bin, kind, subject, title and summary, never its detail, in at most <see cref="MaxLine"/> characters.</summary>
    public static string Line(CardRow card, bool push = false)
    {
        var bin = card.Bin switch { CardBin.Ring => "ring", CardBin.ForYou => "for you", _ => "handled" };
        var title = Cut(card.Title.ReplaceLineEndings(" ").Trim(), MaxTitle);
        var head = $"- {card.Id} [{bin}, {card.Kind}{(push ? ", " + PushMark : "")}] about {card.Subject}: {title}";
        var choices = card.Choices.Length == 0 ? "" : $" Choices: {string.Join(", ", card.Choices.Select((c, i) => $"{i + 1} {Cut(c.Label, 40)}"))}.";
        // What is left of the line once the head, the full stop and the choices are in, less the parentheses and room for any closed by Balanced.
        var room = MaxLine - head.Length - 1 - choices.Length - 3 - 4;
        // A card with questions says its options by tag after the question (#953), cut with the rest to the room the line has.
        var words = card.Summary is { Length: > 0 } ? card.Summary + (card.Questions is { Length: > 0 } qs ? " " + CardAnswers.OptionsLine(qs) : "") : null;
        var summary = words is { Length: > 0 } s && s.ReplaceLineEndings(" ").Trim() is { Length: > 0 } said && room >= MinSummary
            ? $" ({Balanced(Cut(said, room))})"
            : title.EndsWith(')') ? " ()" : "";
        return $"{head}{summary}.{choices}";
    }

    private static string Cut(string text, int length) => text.Length > length ? text[..(length - 1)].TrimEnd() + "\u2026" : text;

    // A cut can leave a parenthesis open, and the parse reads the summary back from the parenthesis that closes at the line's end: each one
    // left open is closed, so the title is never taken for part of the summary.
    private static string Balanced(string text)
    {
        var open = 0;
        foreach (var c in text)
        {
            open = c == '(' ? open + 1 : c == ')' && open > 0 ? open - 1 : open;
        }
        return open == 0 ? text : text + new string(')', Math.Min(open, 4));
    }

    [GeneratedRegex(@"^(?:A card|\d+ cards) opened:$")]
    private static partial Regex HeaderLine();

    [GeneratedRegex(@"^- (?<id>\S+) \[(?<bin>[^\],]+)(?:, (?<kind>[^\],]+))?(?:, (?<push>push))?\] about (?<subject>\S+): (?<rest>.*)$")]
    private static partial Regex CardLine();

    [GeneratedRegex(@" Choices: (?<list>\d+ .*)\.$")]
    private static partial Regex ChoicesTail();

    [GeneratedRegex(@", (?=\d+ )")]
    private static partial Regex ChoiceSplit();

    /// <summary>Reads a message <see cref="Compose"/> made; false for any other, including one with a card line it cannot read.</summary>
    public static bool TryParse(string message, [NotNullWhen(true)] out CardNoticeMessage? notice)
    {
        notice = null;
        var lines = message.ReplaceLineEndings("\n").Trim().Split('\n');
        if (lines.Length < 2 || !HeaderLine().IsMatch(lines[0].Trim()))
        {
            return false;
        }
        var cards = new List<CardNoticeCard>();
        string? instruction = null;
        foreach (var line in lines[1..])
        {
            if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                if (instruction is not null || Card(line) is not { } card)
                {
                    return false;
                }
                cards.Add(card);
            }
            else if (line.Trim().Length > 0)
            {
                if (cards.Count == 0 || instruction is not null)
                {
                    return false;
                }
                instruction = line.Trim();
            }
        }
        if (cards.Count == 0)
        {
            return false;
        }
        notice = new CardNoticeMessage(lines[0].Trim(), [.. cards], instruction);
        return true;
    }

    private static CardNoticeCard? Card(string line)
    {
        var m = CardLine().Match(line);
        if (!m.Success)
        {
            return null;
        }
        var rest = m.Groups["rest"].Value;
        string[] choices = [];
        if (ChoicesTail().Match(rest) is { Success: true } tail)
        {
            choices = [.. ChoiceSplit().Split(tail.Groups["list"].Value).Select(c => c[(c.IndexOf(' ') + 1)..])];
            // The line's own full stop comes before " Choices:", so it stays.
            rest = rest[..tail.Index];
        }
        if (!rest.EndsWith('.'))
        {
            return null;
        }
        rest = rest[..^1];
        var title = rest;
        string? detail = null;
        if (rest.EndsWith(')') && OpeningOf(rest) is var open and > 0 && rest[open - 1] == ' ')
        {
            title = rest[..(open - 1)];
            detail = rest[(open + 1)..^1];
            if (detail.Length == 0)
            {
                detail = null;
            }
        }
        return new CardNoticeCard(m.Groups["id"].Value, m.Groups["bin"].Value, m.Groups["subject"].Value, title, detail, choices,
            m.Groups["kind"] is { Success: true } kind ? kind.Value : null, m.Groups["push"].Success);
    }

    // The index of the parenthesis that closes at the end of text, or -1.
    private static int OpeningOf(string text)
    {
        var depth = 0;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            if (text[i] == ')')
            {
                depth++;
            }
            else if (text[i] == '(' && --depth == 0)
            {
                return i;
            }
        }
        return -1;
    }
}
