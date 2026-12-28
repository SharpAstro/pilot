using System.Text;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// <c>pilot cards</c> as Markdown, for <c>--output-format markdown</c> and <c>rich</c>: the same cards in the same order as
/// <see cref="PilotCommand.Cards"/>, each a heading with its detail, its link as a link and its choices as a numbered list
/// with the commands that answer or dismiss it in code spans.
/// </summary>
internal static class CardsMarkdown
{
    /// <param name="links">Whether each card id is a link to its <c>pilot://card/&lt;id&gt;</c> page (rich output only); <paramref name="node"/> is another node's name, for <c>?node=</c>.</param>
    internal static string Build(SnapshotEvent snapshot, bool all = false, bool links = false, string? node = null)
    {
        var cards = snapshot.Cards
            .Where(c => (all || c.State == CardState.Open) && c.Held is null)
            .OrderBy(c => c.State)
            .ThenBy(c => c.Bin)
            .ThenByDescending(c => c.RungAt)
            .ToList();
        if (cards.Count == 0)
        {
            return all ? "No cards.\n" : "No open cards.\n";
        }
        var text = new StringBuilder();
        text.AppendLine("# pilot cards").AppendLine();
        foreach (var card in cards)
        {
            Card(text, card, links, node, whole: false);
        }
        return text.ToString();
    }

    /// <summary><c>pilot card show</c> as Markdown: one card, its detail and script uncut.</summary>
    internal static string Whole(CardRow card, bool links = false, string? node = null)
    {
        var text = new StringBuilder();
        Card(text, card, links, node, whole: true);
        return text.ToString();
    }

    private static void Card(StringBuilder text, CardRow card, bool links, string? node, bool whole)
    {
        var bin = card.Bin switch { CardBin.Ring => "RING", CardBin.ForYou => "for you", _ => "handled" };
        text.AppendLine($"## {(links ? CardLinks.MarkdownLink(card.Id, node) : card.Id)} · {bin} · {Markdown.Text(card.Title)}").AppendLine();
        if (card.State == CardState.Closed)
        {
            var by = card.ClosedBy is { } closedBy ? $", by {closedBy}" : "";
            text.AppendLine($"**closed**: {Markdown.Text($"{card.Outcome}{by}")}").AppendLine();
        }
        if (CardLeg.Of(card) is { } leg)
        {
            text.AppendLine($"leg `{leg}`").AppendLine();
        }
        if (card.Summary is { Length: > 0 } summary)
        {
            text.AppendLine(Markdown.Text(summary)).AppendLine();
        }
        // The questions' options by tag (#953), as the row carries them; the numbered choices below stay for pilot answer.
        if (card.Questions is { Length: > 0 } questions)
        {
            text.AppendLine(string.Join("\\\n", CardAnswers.Lines(questions).Select(Markdown.Text))).AppendLine();
        }
        if (card.Detail is { Length: > 0 } detail)
        {
            // A hard line break per line, as the plain output keeps the detail's lines.
            var said = (whole ? null : ScriptReviewWords.ShownDetail(card.Id, detail)) ?? detail;
            text.AppendLine(string.Join("\\\n", said.Split('\n').Select(l => Markdown.Text(l.TrimEnd('\r'))))).AppendLine();
        }
        if (whole && card.Decoded is { } decoded)
        {
            foreach (var (head, body) in PilotCommand.DecodedParts(decoded))
            {
                text.AppendLine(Markdown.Text(head)).AppendLine();
                if (body.Length == 0)
                {
                    continue;
                }
                // A fence longer than any run of backticks in the file, so nothing in it ends the block.
                var fence = new string('`', Math.Max(3, body.Max(LongestBackticks) + 1));
                text.AppendLine(fence);
                foreach (var line in body)
                {
                    text.AppendLine(line);
                }
                text.AppendLine(fence).AppendLine();
            }
        }
        if (card.Link is { } link)
        {
            text.AppendLine($"[{Markdown.Text(link)}]({(link.Contains(' ') ? $"<{link}>" : link)})").AppendLine();
        }
        if (card.State == CardState.Open && card.Answering is { } answering)
        {
            // An answer underway (#792): the same line as the plain output and the GUI.
            text.AppendLine($"**underway**: {Markdown.Text(answering.Line())}").AppendLine();
        }
        if (card.State == CardState.Open)
        {
            for (var i = 0; i < card.Choices.Length; i++)
            {
                var status = card.Choices[i].Status is { } s ? $" (checks {Markdown.Text(s)})" : "";
                text.AppendLine($"{i + 1}. {Markdown.Text(card.Choices[i].Label)}{status}: `pilot answer {card.Id} {i + 1}`");
                // What the choice does next (#953), indented under its list item.
                if (card.Choices[i].Consequence is { Length: > 0 } consequence)
                {
                    text.AppendLine($"   {Markdown.Text(consequence)}");
                }
                // What it costs (#955), on the line after the consequence.
                if (card.Choices[i].Cost is { Length: > 0 } cost)
                {
                    text.AppendLine($"   {Markdown.Text(cost)}");
                }
            }
            text.AppendLine().AppendLine($"or: `pilot dismiss {card.Id}`").AppendLine();
        }
    }

    private static int LongestBackticks(string line)
    {
        var (longest, run) = (0, 0);
        foreach (var c in line)
        {
            run = c == '`' ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        return longest;
    }
}
