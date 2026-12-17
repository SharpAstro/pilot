using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Pilot.Contracts;

/// <summary>
/// One question a card asks of the person (#953): its text and its options, recommended first, so a client draws one list per question
/// and sends one answer for all of them (<see cref="CardAnswers"/>). Optional on the wire like <see cref="CardRow.Questions"/>.
/// </summary>
public sealed record CardQuestion
{
    /// <summary>The question as the reviewer asked it.</summary>
    public required string Text { get; init; }

    /// <summary>
    /// The question as an answer line names it (<c>Is a leg done? =&gt; mark it done</c>): the text cleaned and cut, which the node reads back
    /// to tell which question a line answers. Null reads as <see cref="Text"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnswerAs { get; init; }

    /// <summary>The options, the recommended ones first; empty for a question only own words answer.</summary>
    public CardOption[] Options { get; init => field = value ?? []; } = [];
}

/// <summary>One option of a <see cref="CardQuestion"/>.</summary>
public sealed record CardOption
{
    /// <summary>The tag the node reads in own words: <c>A</c> on a card with one question, <c>1A</c> on a card with several.</summary>
    public required string Tag { get; init; }

    /// <summary>The option's one-line label.</summary>
    public required string Label { get; init; }

    /// <summary>What follows from it, and what it misses; null when the reviewer said neither.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Explanation { get; init; }

    /// <summary>Whether the reviewer recommends it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Recommended { get; init; }

    /// <summary>The words this pick sends as its answer: one line, naming its question when the card asks several.</summary>
    public required string Answer { get; init; }
}

/// <summary>What a person gave for one question: an option by its tag, or own words.</summary>
public readonly record struct CardPick(string? Tag, string? Words)
{
    /// <summary>The option tagged <paramref name="tag"/>.</summary>
    public static CardPick Option(string tag) => new(tag, null);

    /// <summary>Own words, never read as tags.</summary>
    public static CardPick Own(string words) => new(null, words);
}

/// <summary>
/// The one composer of a card's answer (#953): a pick or own words per question become the words sent through the choice that asks for words,
/// one line per question. Every client composes here, so the node reads the same words whoever sent them.
/// </summary>
public static partial class CardAnswers
{
    /// <summary>
    /// The words for <paramref name="picks"/> (one per question, in order), or null while a question is unanswered, a pick names no option of
    /// its question or the picks do not match the questions: an answer never goes out with a question left open.
    /// </summary>
    public static string? Compose(IReadOnlyList<CardQuestion> questions, IReadOnlyList<CardPick?> picks)
    {
        if (questions.Count == 0 || picks.Count != questions.Count)
        {
            return null;
        }
        var lines = new List<string>();
        for (var n = 0; n < questions.Count; n++)
        {
            if (picks[n] is not { } pick)
            {
                return null;
            }
            if (pick.Tag is { Length: > 0 } tag)
            {
                if (questions[n].Options.FirstOrDefault(o => string.Equals(o.Tag, tag, StringComparison.OrdinalIgnoreCase)) is not { } option)
                {
                    return null;
                }
                lines.Add(option.Answer);
                continue;
            }
            var words = string.Join(' ', (pick.Words ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (words.Length == 0)
            {
                return null;
            }
            // Own words name their question on a card of several; on a card of one they are as written, unless they would read as tags.
            lines.Add(questions.Count > 1 || OnlyTags(words) ? $"{questions[n].AnswerAs ?? questions[n].Text} => {words}" : words);
        }
        return string.Join('\n', lines);
    }

    // Words the node would take for option tags (A, 1A 2B), which own words never are.
    private static bool OnlyTags(string words) =>
        words.Split([' ', ',', ';', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(t => t.TrimEnd('.')).Where(t => t.Length > 0 && !t.Equals("and", StringComparison.OrdinalIgnoreCase))
            .All(t => TagWord().IsMatch(t));

    [GeneratedRegex(@"^(\d+)?[A-Za-z]$")]
    private static partial Regex TagWord();

    /// <summary>Every option by its tag on one line (<c>1A: keep it (recommended). 1B: drop it.</c>), no explanation: the notice's share.</summary>
    public static string OptionsLine(IReadOnlyList<CardQuestion> questions) =>
        string.Join(' ', questions.SelectMany(q => q.Options).Select(o => $"{o.Tag}: {o.Label.TrimEnd('.')}{(o.Recommended ? " (recommended)" : "")}."));

    /// <summary>The options of every question as text lines, each by its tag (<c>A (recommended): label. explanation</c>), for a client that draws no list.</summary>
    public static IEnumerable<string> Lines(IReadOnlyList<CardQuestion> questions)
    {
        for (var n = 0; n < questions.Count; n++)
        {
            yield return questions.Count > 1 ? $"{n + 1}. {questions[n].Text}" : questions[n].Text;
            foreach (var option in questions[n].Options)
            {
                yield return $"{option.Tag}{(option.Recommended ? " (recommended)" : "")}: {option.Label.TrimEnd('.')}.{(option.Explanation is { Length: > 0 } e ? " " + e : "")}";
            }
        }
    }
}
