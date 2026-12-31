using System.Globalization;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// One card for every ask the node holds (<see cref="SessionAsks"/>, pilot #2243), answered by its buttons, by the person in the
/// watchtower's chat or from the phone, so nobody opens the session. A question rings at once. A permission prompt stands in For you,
/// silent, and rings only once it has outlasted Claude Code's own limit (#2086, <see cref="Look"/>), held or cut off: one that ends by
/// itself bothers nobody. The card closes with the ask's end. No investigator is started for it: only the person can answer.
/// <para>
/// An ask that ended without an answer still takes one (<see cref="SessionAsks.Late"/>). One whose session went on has its card closed,
/// and a late answer is taken all the same. One the node merely stopped holding (a restart, the bound) keeps its card, which says so once
/// the session is seen to still stand at the prompt, and rings by the same patience.
/// </para>
/// </summary>
public sealed partial class SessionAskCards(NodeState state, SessionAsks asks, TimeProvider time)
{
    /// <summary>How long Claude Code's built-in safety check lets its own prompt stand (measured on 2.1.358: 120.0 s).</summary>
    public static readonly TimeSpan SafetyCheckEnds = TimeSpan.FromMinutes(2);

    /// <summary>The label of the choice that answers a question in the person's own words.</summary>
    public const string OwnWordsLabel = "Answer in your words";

    private const string AskPart = "/ask/";

    // The paragraph a failed late answer adds to the card, replaced by the next one.
    private const string NotDelivered = "The answer could not be delivered: ";

    /// <summary>The subject of the card of ask <paramref name="askId"/> of the session of row <paramref name="rowId"/>.</summary>
    public static string Subject(string rowId, string askId) => Verbs.SessionTarget(rowId) + AskPart + askId;

    /// <summary>The session's row id and the ask's id of a <see cref="CardKinds.SessionAsk"/> card's subject; null for any other subject.</summary>
    public static (string RowId, string AskId)? Parse(string subject)
    {
        var at = subject.IndexOf(AskPart, StringComparison.Ordinal);
        return at > 0 && subject.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal)
            ? (subject[Verbs.SessionTargetPrefix.Length..at], subject[(at + AskPart.Length)..])
            : null;
    }

    /// <summary>The ids of the session rows that an open card asks for: no other card says that such a session waits.</summary>
    public static HashSet<string> Asking(IEnumerable<CardRow> cards) =>
        cards.Where(c => c.State == CardState.Open && c.Kind == CardKinds.SessionAsk)
            .Select(c => Parse(c.Subject)?.RowId)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Raises the card of an ask that opened, says on that of one cut off that its session still stands at it (<see cref="Look"/> rings
    /// it), closes that of one that was answered or whose session went on. An ask cut off otherwise (closed, the bound, the node stopping) keeps its card as it is.
    /// </summary>
    public void Changed(SessionAskChange change)
    {
        if (change.Standing)
        {
            if (CardOf(change.Ask.Id) is { } standing)
            {
                state.UpdateCard(standing.Id, standing.Title, CutDetail(change.Ask, RowOf(change.Ask)), standing.Choices, standing.Link);
            }
        }
        else if (change.End is null)
        {
            Raise(change.Ask);
        }
        else if (change.End is SessionAskEnd.Answered or SessionAskEnd.Hook or SessionAskEnd.GoneOn && CardOf(change.Ask.Id) is { } card)
        {
            state.CloseCard(card.Id, change.End == SessionAskEnd.Answered ? change.Outcome ?? "answered" : $"ended by itself at {Clock(time.GetUtcNow())}, the session went on", "node");
        }
    }

    /// <summary>Whether an answer to <paramref name="card"/> is taken: it is open, or it is a session's ask that still takes a late one.</summary>
    public bool TakesAnswer(CardRow card) => card.State == CardState.Open || LateOf(card) is not null;

    /// <summary>The late ask of a <see cref="CardKinds.SessionAsk"/> card, or null.</summary>
    public LateAsk? LateOf(CardRow card) =>
        card.Kind == CardKinds.SessionAsk && Parse(card.Subject) is var (_, askId) ? asks.Late(askId) : null;

    /// <summary>A late answer did not reach the session: its card is open, with the reason on it.</summary>
    public void Failed(string askId, string reason)
    {
        if (AnyCardOf(askId) is not { } card)
        {
            return;
        }
        state.ReopenCard(card.Id, refusedAnswer: false);
        var detail = card.Detail ?? "";
        state.UpdateCard(card.Id, card.Title, $"{detail[..^FailureOn(card).Length]}\n\n{NotDelivered}{reason}", card.Choices, card.Link);
    }

    // The paragraph on the card that says its last answer did not arrive, with the blank line before it; empty when there is none.
    private static string FailureOn(CardRow card) =>
        card.Detail is { } detail && detail.IndexOf("\n\n" + NotDelivered, StringComparison.Ordinal) is var at and >= 0 ? detail[at..] : "";

    /// <summary>A late answer is with the session: its card, if open, closes with how it was answered.</summary>
    public void SentLate(string askId, string outcome)
    {
        if (CardOf(askId) is { } card)
        {
            state.CloseCard(card.Id, outcome, "node");
        }
    }

    /// <summary>
    /// What the session is said for a late <paramref name="answer"/>. The call's input is not repeated: the session has it, and it can
    /// hold a secret, while what is said is kept in the node's ledger.
    /// </summary>
    public string LateWords(LateAsk late, AskAnswer answer)
    {
        var lead = late is { MayStand: false, EndedAt: { } ended }
            ? $"This answer comes late: your request ({late.Ask.Tool}) ended without it at {Clock(ended)} and you went on."
            : $"The request for this answer ({late.Ask.Tool}) ended without a decision, so your turn is restarted with it.";
        var said = !answer.Allow ? $"The person refuses it: {(answer.Message is { Length: > 0 } why ? why : "no reason given")}"
            : answer.Answers is { } answers ? "The person answers: " + string.Join("; ", answers.Select(a => $"{a.Key} {a.Value}"))
            : "The person allows it. If that call is still needed, send exactly the same one again: it is let through once.";
        return $"{lead} {said}";
    }

    /// <summary>
    /// Rings the card of every permission prompt that has stood for <paramref name="patience"/>, held or cut off and since seen still
    /// standing, and closes a card whose ask is gone: neither held nor taking a late answer any more.
    /// </summary>
    public void Look(DateTimeOffset now, TimeSpan patience)
    {
        var pending = asks.Pending();
        foreach (var card in OpenAskCards())
        {
            if (Parse(card.Subject) is var (_, askId) && pending.FirstOrDefault(a => a.Id == askId) is { } ask)
            {
                // Held: rung below.
            }
            else
            {
                var late = LateOf(card);
                if (card.Answering is null && late is null)
                {
                    state.CloseCard(card.Id, "the ask is gone: it ended, or the node was restarted since", "node");
                }
                else if (card is { Bin: CardBin.ForYou, Answering: null } && late is { Standing: true } && now - late.Ask.At >= patience)
                {
                    state.UpdateCard(card.Id, card.Title, CutDetail(late.Ask, RowOf(late.Ask)) + FailureOn(card), card.Choices, card.Link, bin: CardBin.Ring);
                }
                continue;
            }
            if (card.Bin == CardBin.ForYou && !ask.IsQuestion && now - ask.At >= patience)
            {
                state.UpdateCard(card.Id, card.Title, Detail(ask, RowOf(ask), rung: true), card.Choices, card.Link, bin: CardBin.Ring);
            }
        }
    }

    /// <summary>The person dismissed the card of an open ask: it is denied, so no session is left standing at it.</summary>
    public void Dismissed(CardRow card)
    {
        if (Parse(card.Subject) is var (_, askId) && asks.Pending().FirstOrDefault(a => a.Id == askId) is { } ask)
        {
            asks.Answer([ask.SessionId], ask.Id, AskAnswer.Denied(CardKinds.SessionAskDismissedWords));
        }
    }

    /// <summary>
    /// The answers that the person's own words give to <paramref name="questions"/>: with one question the words are its answer, with
    /// several each takes the line that names it (<c>question =&gt; answer</c>, as <see cref="CardAnswers"/> composes them) or its tag
    /// (<c>1A 2B</c>). Words that are tags or an option's label are that option. A question nothing names is left out.
    /// </summary>
    public static Dictionary<string, string> AnswersFrom(IReadOnlyList<AskQuestion> questions, string words)
    {
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = words.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var n = 0; n < questions.Count; n++)
        {
            var question = questions[n];
            var named = Key(question) + " => ";
            var line = lines.FirstOrDefault(l => l.StartsWith(named, StringComparison.Ordinal));
            if (line is not null)
            {
                answers[question.Question] = Picked(question, line[named.Length..], n);
            }
            else if (questions.Count == 1)
            {
                answers[question.Question] = Picked(question, words.Trim(), n);
            }
            else if (Tagged(question, words, n) is { } tagged)
            {
                answers[question.Question] = tagged;
            }
        }
        return answers;
    }

    private static string Picked(AskQuestion question, string words, int number) =>
        question.Options.FirstOrDefault(o => string.Equals(o.Label, words, StringComparison.OrdinalIgnoreCase))?.Label
        ?? (words.Split([' ', ',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries).All(t => TagWord().IsMatch(t)) ? Tagged(question, words, number) : null)
        ?? words;

    // The labels of the options whose tags stand in the words for question <number> (a tag with no number is this one's only when it is the only question asked for).
    private static string? Tagged(AskQuestion question, string words, int number)
    {
        var labels = new List<string>();
        foreach (var token in words.Split([' ', ',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (TagWord().Match(token.TrimEnd('.')) is not { Success: true } tag
                || tag.Groups[1].Success && int.Parse(tag.Groups[1].Value, CultureInfo.InvariantCulture) != number + 1
                || !tag.Groups[1].Success && number > 0)
            {
                continue;
            }
            var option = char.ToUpperInvariant(tag.Groups[2].Value[0]) - 'A';
            if (option < question.Options.Count)
            {
                labels.Add(question.Options[option].Label);
            }
        }
        return labels.Count == 0 ? null : question.MultiSelect ? string.Join(", ", labels) : labels[0];
    }

    [GeneratedRegex(@"^(\d+)?([A-Za-z])$")]
    private static partial Regex TagWord();

    // A question on one line, as an answer line names it.
    private static string Key(AskQuestion question) => Regex.Replace(question.Question, @"\s+", " ").Trim();

    private static CardQuestion[] Lists(IReadOnlyList<AskQuestion> questions) =>
        [.. questions.Select((q, n) => new CardQuestion
        {
            Text = q.Question,
            AnswerAs = Key(q),
            Options = [.. q.Options.Select((o, i) => new CardOption
            {
                Tag = (questions.Count > 1 ? (n + 1).ToString(CultureInfo.InvariantCulture) : "") + (char)('A' + i),
                Label = o.Label,
                Explanation = o.Description,
                Answer = questions.Count > 1 ? $"{Key(q)} => {o.Label}" : o.Label,
            })],
        })];

    private CardRow[] OpenAskCards() => [.. state.Cards(openOnly: true).Where(c => c.Kind == CardKinds.SessionAsk)];

    private CardRow? CardOf(string askId) => OpenAskCards().FirstOrDefault(c => Parse(c.Subject)?.AskId == askId);

    private CardRow? AnyCardOf(string askId) => state.Cards().FirstOrDefault(c => c.Kind == CardKinds.SessionAsk && Parse(c.Subject)?.AskId == askId);

    private string Clock(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, time.LocalTimeZone).ToString("HH:mm", CultureInfo.InvariantCulture);

    private SessionRow? RowOf(SessionAsk ask) => state.Sessions().FirstOrDefault(s =>
        s.SessionId == ask.SessionId || s.EarlierSessionIds?.Contains(ask.SessionId) == true);

    private void Raise(SessionAsk ask)
    {
        var row = RowOf(ask);
        // A row the tracker has not made yet is named as Claude Code names a background session's job: the start of its session id.
        var rowId = row?.Id ?? ask.SessionId[..Math.Min(8, ask.SessionId.Length)];
        var subject = Subject(rowId, ask.Id);
        var target = Verbs.SessionTarget(rowId);
        var who = (row?.Name ?? "A session") + (row?.Flight is { } flight ? $" ({flight}{(row.Leg is { } leg ? "/" + leg : "")})" : "");
        List<CardChoice> choices = [];
        CardQuestion[]? questions = null;
        string title;
        if (ask.IsQuestion)
        {
            title = AskCardParts.QuestionTitle(who, ask.Questions);
            var own = new CardChoice { Label = OwnWordsLabel, Verb = Verbs.AnswerAsk, Target = target, Args = [ask.Id, "words"], AsksFor = "Your answer" };
            if (AskCardParts.ByButtons(ask.Questions) is { } only)
            {
                choices.AddRange(AskCardParts.Options(only, ask.Id, target));
                choices.Add(own);
            }
            else if (ask.Questions is { Count: > 0 } all)
            {
                questions = Lists(all);
                choices.Add(own with { AsksFor = all.Count > 1 ? "Your answer to each question, such as 1A 2B" : "Your answer" });
            }
            choices.Add(AskCardParts.Choice(Watchtower.DeclineLabel, ask.Id, target, "deny"));
        }
        else
        {
            title = AskCardParts.LeaveTitle(who, ask.Tool, PendingAsk.SummaryOf(ask.Input));
            choices.Add(AskCardParts.Choice("Allow once", ask.Id, target, "allow"));
            choices.Add(AskCardParts.Choice("Deny it", ask.Id, target, "deny"));
        }
        state.RaiseCard(ask.IsQuestion ? CardBin.Ring : CardBin.ForYou, CardKinds.SessionAsk, subject, title, Detail(ask, row, rung: false), choices,
            questions: questions, questionsAction: "Send the answers");
    }

    private string CutDetail(SessionAsk ask, SessionRow? row)
    {
        var parts = new List<string>
        {
            $"{Who(ask, row)}: the request for your answer ended without a decision, and the session still stands at it.",
            "An answer stops its process and restarts its turn with your answer; its name, model and jobs stay.",
        };
        if (!ask.IsQuestion && time.GetUtcNow() < ask.At + SafetyCheckEnds)
        {
            parts.Add($"If it is Claude Code's own safety check, it ends by itself at {Clock(ask.At + SafetyCheckEnds)} and the session works another way.");
        }
        if ((ask.IsQuestion ? AskCardParts.QuestionsDetail(ask.Questions) : AskCardParts.Call(ask.Input)) is { Length: > 0 } call)
        {
            parts.Add(call);
        }
        return string.Join("\n\n", parts);
    }

    private static string Who(SessionAsk ask, SessionRow? row)
    {
        var place = row?.Flight is { } flight ? $", flight {flight}{(row.Leg is { } leg ? $", leg {leg}" : "")}" : "";
        return $"Session {row?.Name ?? ask.SessionId}{place}{(ask.AgentId is null ? "" : ", a subagent of it")}";
    }

    // Who asks, how long an answer surely counts, and the whole call or every question.
    private string Detail(SessionAsk ask, SessionRow? row, bool rung)
    {
        var parts = new List<string> { $"{Who(ask, row)} is held until this is answered." };
        if (ask.IsQuestion)
        {
            if (AskCardParts.QuestionsDetail(ask.Questions) is { } listed)
            {
                parts.Add(listed);
            }
        }
        else
        {
            var ends = Clock(ask.At + SafetyCheckEnds);
            parts.Add(rung
                ? "It has outlasted the limit of Claude Code's own safety check, so it stands until it is answered."
                : $"If it is Claude Code's own safety check, it ends by itself at {ends} and the session works another way: an answer is sure to count until then.");
            if (AskCardParts.Call(ask.Input) is { Length: > 0 } call)
            {
                parts.Add(call);
            }
        }
        return string.Join("\n\n", parts);
    }
}
