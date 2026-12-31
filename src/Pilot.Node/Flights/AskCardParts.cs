using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// What the card of an ask says, for the watchtower's own prompts (<see cref="Watchtower"/>) and for those of any other session the node
/// holds (<see cref="SessionAskCards"/>, pilot #2243): one title, one whole call and one button per option, so the two read the same.
/// </summary>
internal static class AskCardParts
{
    private const int TitleLength = 160;

    public static string QuestionTitle(string who, IReadOnlyList<AskQuestion>? questions) =>
        $"{who} asks you: {Clip(questions is { Count: > 0 } all ? all[0].Question : "a question", TitleLength)}";

    public static string LeaveTitle(string who, string tool, string? summary) => $"{who} asks leave to {PermissionAsks.Describe(tool, summary)}";

    /// <summary>Every question with its options, or null for none.</summary>
    public static string? QuestionsDetail(IReadOnlyList<AskQuestion>? questions) =>
        questions is { Count: > 0 } all
            ? string.Join("\n\n", all.Select(q => q.Question + "\n" + string.Join("\n", q.Options.Select(o => o.Description is { Length: > 0 } d ? $"- {o.Label}: {d}" : $"- {o.Label}"))))
            : null;

    /// <summary>The one question a button per option answers: a single one with a single choice and options; null for anything with more to it.</summary>
    public static AskQuestion? ByButtons(IReadOnlyList<AskQuestion>? questions) =>
        questions is [{ MultiSelect: false } only] && only.Options.Count > 0 ? only : null;

    /// <summary>A button for each option of <paramref name="only"/>, answering ask <paramref name="askId"/> at <paramref name="target"/>.</summary>
    public static IEnumerable<CardChoice> Options(AskQuestion only, string askId, string target) =>
        only.Options.Select(o => new CardChoice
        {
            Label = o.Label, Verb = Verbs.AnswerAsk, Target = target,
            Args = [askId, "answer", new JsonObject { [only.Question] = o.Label }.ToJsonString()],
            Consequence = o.Description is { Length: > 0 } d ? (d.EndsWith('.') ? d : d + ".") : null,
        });

    public static CardChoice Choice(string label, string askId, string target, string word) =>
        new() { Label = label, Verb = Verbs.AnswerAsk, Target = target, Args = [askId, word] };

    /// <summary>Whole, never cut: Allow runs the whole call, so the card shows all of what it allows (PIL855's review).</summary>
    public static string Call(JsonElement input) => input.ValueKind == JsonValueKind.Object ? input.GetRawText().Trim() : "";

    public static string Clip(string text, int length)
    {
        var line = text.Trim();
        return line.Length <= length ? line : line[..(length - 1)].TrimEnd() + "…";
    }
}
