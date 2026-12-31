using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>
/// The words of <see cref="Verbs.AnswerAsk"/> after its target, read one way for the watchtower and for a session: the ask's id,
/// then <c>allow</c>, <c>always</c>, <c>deny [why…]</c>, <c>answer &lt;json&gt;</c> or <c>words &lt;text&gt;</c>.
/// </summary>
/// <param name="Id">The ask they name.</param>
/// <param name="Answer">What they say; an allow for <paramref name="Always"/>.</param>
/// <param name="Always">Whether the allow is to be kept as a rule.</param>
public sealed record AskWords(string Id, AskAnswer Answer, bool Always)
{
    /// <summary>A question answered in the person's own words (<c>words &lt;text&gt;</c>), read against the ask's questions; null otherwise.</summary>
    public string? Words { get; init; }

    /// <summary>The words, or why they are none; <paramref name="takes"/> names what the target takes, for that reason.</summary>
    public static (AskWords? Words, string? Error) Read(IReadOnlyList<string> args, string takes)
    {
        if (args.Count < 2 || args[0].Trim().Length == 0)
        {
            return (null, $"{Verbs.AnswerAsk} takes the ask's id (the chat page's asks), then {takes} (deny [why], answer <json of question to answer>)");
        }
        var id = args[0].Trim();
        switch (args[1].Trim().ToLowerInvariant())
        {
            case "allow":
                return (new AskWords(id, AskAnswer.Allowed, false), null);
            case "always":
                return (new AskWords(id, AskAnswer.Allowed, true), null);
            case "deny":
                return (new AskWords(id, AskAnswer.Denied(string.Join(' ', args.Skip(2)).Trim()), false), null);
            case "words":
                return string.Join(' ', args.Skip(2)).Trim() is { Length: > 0 } said
                    ? (new AskWords(id, AskAnswer.Allowed, false) { Words = said }, null)
                    : (null, $"{Verbs.AnswerAsk} {id} words takes the answer in your own words");
            case "answer":
                return args.Count < 3 || AnswersOf(string.Join(' ', args.Skip(2))) is not { } answers
                    ? (null, $"{Verbs.AnswerAsk} {id} answer takes a JSON object of each question's text to its answer")
                    : (new AskWords(id, new AskAnswer(true, Answers: answers), false), null);
            default:
                return (null, $"{Verbs.AnswerAsk} {id} takes {takes}, not '{args[1]}'");
        }
    }

    /// <summary>A question's answers from a JSON object (each value a label, or an array of labels joined by a comma); null when it is no such object.</summary>
    internal static Dictionary<string, string>? AnswersOf(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject given)
            {
                return null;
            }
            var answers = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (question, value) in given)
            {
                answers[question] = value switch
                {
                    JsonArray many => string.Join(", ", many.Select(v => v?.GetValue<string>() ?? "")),
                    JsonValue one => one.GetValue<string>(),
                    _ => throw new JsonException("an answer is text"),
                };
            }
            return answers;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
