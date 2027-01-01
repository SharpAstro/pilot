using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>The cards that belong to the review and the head it read; they close when either is overtaken (pilot #527).</summary>
    private static readonly string[] ReviewCardKinds = [DesignKind, FixCappedKind, FixOfferKind, FixFailedKind, NoFixerKind, ReadyKind, WaitKind, PointsWaitingKind];

    /// <summary>The label of the design card's Answer choice.</summary>
    public const string AnswerLabel = "Answer in your own words";

    /// <summary>
    /// Each design question in full with its path:line, and each option by the tag its button or the body gives it (<see cref="OptionTag"/>)
    /// with its consequence and what it misses of the criteria (<c>A. reword the doc: misses: the AC that the code follows the documented
    /// ladder</c>), so the ring says which criterion each option fails.
    /// </summary>
    private static string DesignDetail(IReadOnlyList<DesignQuestion> questions) =>
        string.Join('\n', questions.Select((q, n) => $"{QuestionNumber(questions, n)}{q.Finding.Path}:{q.Finding.Line} {q.Question}"
            + string.Concat(q.RecommendedFirst.Select((o, i) => $"\n{OptionTag(questions, n, i)}. {o.Text}{DesignOptionWords(o)}{(o.Recommended ? " (recommended)" : "")}"))));

    // "1. " before each question of a card with several, nothing on a card with one.
    private static string QuestionNumber(IReadOnlyList<DesignQuestion> questions, int n) => questions.Count > 1 ? $"{n + 1}. " : "";

    /// <summary>The letter an option goes by: A for the first (the recommended), B, C and so on.</summary>
    private static char OptionLetter(int index) => (char)('A' + index);

    /// <summary>
    /// The tag of option <paramref name="index"/> of question <paramref name="n"/>: its letter on a card with one question (<c>A</c>), the
    /// question's number and the letter on a card with several (<c>2B</c>), so a tag names one option of one question.
    /// </summary>
    private static string OptionTag(IReadOnlyList<DesignQuestion> questions, int n, int index) =>
        questions.Count > 1 ? $"{n + 1}{OptionLetter(index)}" : $"{OptionLetter(index)}";

    /// <summary>The label of the button that picks the option tagged <paramref name="tag"/> when its own words do not fit a button: <c>Pick option A</c>.</summary>
    internal static string PickLabel(string tag) => $"Pick option {tag}";

    /// <summary>
    /// What an option's button says (#797, the owner: a button says plainly what happens, "Measure the nebula fields first (recommended)",
    /// never a bare "Option A" when the words fit): the option's own words, with <c>(recommended)</c> on the recommended one, when they fit a
    /// button whole (<see cref="MaxOptionLabel"/>) in 2 to 5 words (the card rules' button, <see cref="ButtonWordsMin"/> to
    /// <see cref="ButtonWordsMax"/>: a one-word "Keep" does not say what it keeps); never cut. Null when they do not: the button is then
    /// <see cref="PickLabel"/> and the body carries the option's words whole by its tag.
    /// </summary>
    internal static string? OwnWordsLabel(DesignOption option)
    {
        var words = Clean(option.Text, int.MaxValue).TrimEnd('.', ';', ',', ' ');
        if (words.Length == 0)
        {
            return null;
        }
        var label = char.ToUpperInvariant(words[0]) + words[1..] + (option.Recommended ? " (recommended)" : "");
        var count = label.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        return label.Length <= MaxOptionLabel && count is >= ButtonWordsMin and <= ButtonWordsMax && CardSummaries.Usable(label) ? label : null;
    }

    /// <summary>The fewest and most words a button carries (#797): fewer does not say what it does, more is a sentence pasted into a button.</summary>
    internal const int ButtonWordsMin = 2, ButtonWordsMax = 5;

    // The words after an option's text: its consequence, then what it misses; the colon the text takes comes first, a semicolon joins the two.
    private static string DesignOptionWords(DesignOption option)
    {
        var consequence = option.Consequence.Length > 0 ? $": {option.Consequence}" : "";
        if (option.Misses is not { } misses)
        {
            return consequence;
        }
        return $"{(consequence.Length > 0 ? consequence.TrimEnd('.', ';', ' ') + "; " : ": ")}misses: {misses}";
    }

    /// <summary>
    /// The design card's questions as data (#953): each question, its options with the tag the node reads, the label, the explanation, whether
    /// it is recommended and the answer it sends (<see cref="DesignQuestion.AnswerTo"/>), recommended first. Null when there is no question.
    /// </summary>
    internal static CardQuestion[]? DesignQuestions(IReadOnlyList<DesignQuestion> questions) => questions.Count == 0 ? null :
    [
        .. questions.Select((q, n) => new CardQuestion
        {
            Text = Clean(q.Question, int.MaxValue),
            AnswerAs = Clean(q.Question, 200),
            Options = [.. q.RecommendedFirst.Select((o, i) => new CardOption
            {
                Tag = OptionTag(questions, n, i),
                Label = Clean(o.Text, int.MaxValue),
                Explanation = OptionConsequence(o),
                Recommended = o.Recommended,
                Answer = DesignQuestion.AnswerTo(questions, q, o),
            })],
        }),
    ];

    /// <summary>The label of the one action that sends the answer to a design card's questions: what the node does with it, for a PR it fixes and for a flight's.</summary>
    internal static string DesignAnswerAction(bool flightsPr) => flightsPr ? "Send this answer to the flight's last leg" : "Post this answer on the PR";

    /// <summary>
    /// The design card's choices. A press is one whole decision: it is acted on at once and settles the card (<c>ActOnAnswerAsync</c>), so
    /// a button never answers part of what the card asks.
    /// <list type="bullet">
    /// <item>One question: one choice per option, the recommended first, each a <c>review fix</c> whose args are the option's words as the
    /// answer and whose button is the option's own words (<see cref="OwnWordsLabel"/>) or, when they do not fit, <see cref="PickLabel"/> by
    /// its letter.</item>
    /// <item>Several questions: one button that takes every question's recommended answer together (<see cref="RecommendedLabel"/>, its
    /// args one line per question naming the question it answers, as <see cref="DesignQuestion.Decide"/> writes them), when each question has
    /// one. A button per option answered one question and closed the card with the others dropped (the review of #797, c3479); every
    /// option is in the body by its tag instead, and own words take the tags (<c>1A 2B</c>, <see cref="DesignQuestion.ExpandTags"/>).</item>
    /// </list>
    /// Then the free-text Answer, which is the only choice only of a card whose questions have no options, or several questions without a
    /// recommended answer each. The answer a button sends is its hover.
    /// </summary>
    internal static List<CardChoice> DesignChoices(string subject, IReadOnlyList<DesignQuestion> questions)
    {
        var choices = new List<CardChoice>();
        if (questions.Count > 1)
        {
            if (DesignQuestion.RecommendedAnswers(questions) is { } recommended)
            {
                choices.Add(new CardChoice { Label = RecommendedLabel(questions.Count), Verb = Verbs.FixPr, Target = subject, Args = [recommended], Hint = recommended });
            }
            choices.Add(AnswerChoice(subject, questions.Count, tags: questions.Any(q => q.Options.Count > 0)));
            return choices;
        }
        foreach (var question in questions)
        {
            choices.AddRange(question.RecommendedFirst.Select((o, i) =>
            {
                var answer = DesignQuestion.AnswerTo(questions, question, o);
                return new CardChoice
                {
                    Label = OwnWordsLabel(o) ?? PickLabel(OptionTag(questions, 0, i)), Verb = Verbs.FixPr, Target = subject, Args = [answer], Hint = answer,
                    Consequence = OptionConsequence(o), Recommended = o.Recommended,
                };
            }));
        }
        choices.Add(AnswerChoice(subject));
        return choices;
    }

    /// <summary>
    /// What an option's button does, in the reviewer's own words (#953): its consequence, then what it misses; null when the reviewer wrote neither,
    /// so the table's line for the verb is put on instead.
    /// </summary>
    private static string? OptionConsequence(DesignOption option)
    {
        var words = DesignOptionWords(option).TrimStart(':', ' ');
        if (words.Length == 0)
        {
            return null;
        }
        words = char.ToUpperInvariant(words[0]) + words[1..];
        return words.EndsWith('.') ? words : words + ".";
    }

    /// <summary>The label of the one button that takes the recommended answer of each of a card's <paramref name="questions"/> questions together.</summary>
    internal static string RecommendedLabel(int questions) => questions == 2 ? "Take both recommended answers" : $"Take all {questions} recommended answers";

    /// <summary>
    /// The design card's summary (#953, #797 rule 5): each question (numbered on a card with several) and, on a card with one, why it rings.
    /// The options are not said again: the row carries them (<see cref="DesignQuestions"/>) and every text surface prints them by tag from
    /// there. To stay within what the panel draws (<see cref="PanelSummaryChars"/>) the questions end with an ellipsis down to
    /// <see cref="QuestionFloor"/>. Text that <see cref="CardSummaries.Usable"/> would refuse (a path of three segments, a drive path, a
    /// time) keeps its last segment or loses the time; if the line is still refused it is the plain sentence that points to the detail.
    /// </summary>
    internal static string DesignSummary(IReadOnlyList<DesignQuestion> questions)
    {
        const string ReadTheDetail = "The review asks a question of design: read it in the detail.";
        if (questions.Count == 0)
        {
            return ReadTheDetail;
        }
        var line = DesignLine(questions, plain: false);
        if (!CardSummaries.Usable(line))
        {
            line = DesignLine(questions, plain: true);
        }
        return CardSummaries.Usable(line) ? line : ReadTheDetail;
    }

    /// <summary>What the panel draws of a card's summary (<c>CardsView.SummaryChars</c> in Pilot.Ui, which the node does not reference).</summary>
    internal const int PanelSummaryChars = 240;

    // A question cut to less than this is no longer a question.
    private const int QuestionFloor = 60;

    private static string DesignLine(IReadOnlyList<DesignQuestion> questions, bool plain)
    {
        string Words(string text, int max) => Clean(plain ? WithoutLogLooks(text) : text, max);
        string Asked(string question) => question.Length > 0 && question[^1] is '.' or '?' or '!' or '…' ? question : question + ".";
        string Line(int share) => string.Join(' ', questions.Select((q, n) => QuestionNumber(questions, n) + Asked(Words(q.Question, share))));
        var why = questions.Count == 1 && questions[0].WhyRings is { } w ? $" It rings because {w}." : "";
        var whole = Line(int.MaxValue);
        if (whole.Length + why.Length <= PanelSummaryChars)
        {
            return whole + why;
        }
        // The questions share what the numbers and the why leave, each cut with an ellipsis; below the floor the why goes, and the
        // questions are never cut below it.
        var rest = whole.Length - questions.Sum(q => Words(q.Question, int.MaxValue).Length);
        var withWhy = (PanelSummaryChars - rest - why.Length) / questions.Count;
        if (why.Length > 0 && withWhy >= QuestionFloor)
        {
            return Line(withWhy) + why;
        }
        return Line(Math.Max(QuestionFloor, (PanelSummaryChars - rest) / questions.Count));
    }

    /// <summary>
    /// The words of a question as <see cref="CardSummaries.Usable"/> would take them: a path of three segments or a drive path is its last
    /// segment (<c>src/Pilot.Node/Flights/PrReviews.Cards.cs</c> reads <c>PrReviews.Cards.cs</c>), a time of day is gone, a date's time too.
    /// </summary>
    private static string WithoutLogLooks(string text)
    {
        var drive = System.Text.RegularExpressions.Regex.Replace(text, @"[A-Za-z]:\\(?:[\w.-]+\\)*([\w.-]+)", "$1");
        var back = System.Text.RegularExpressions.Regex.Replace(drive, @"(?:[\w.-]*\\){2,}([\w.-]+)", "$1");
        var slash = System.Text.RegularExpressions.Regex.Replace(back, @"(?:[\w.-]*/){3,}([\w.-]+)", "$1");
        var date = System.Text.RegularExpressions.Regex.Replace(slash, @"(\d{4}-\d{2}-\d{2})[T ]\d{2}:\d{2}(?::\d{2})?", "$1");
        return System.Text.RegularExpressions.Regex.Replace(date, @"\b\d{1,2}:\d{2}:\d{2}\b", "");
    }

    /// <summary>
    /// The most a design card's button carries: what two lines of a button hold at the panel's narrowest (<c>CardsView.ButtonFits</c>, 44),
    /// as the card wraps a label to two lines and puts the rest on hover. An option's own words longer than this never go on its button
    /// cut: the button is <see cref="PickLabel"/> and the words are in the card's body by its tag, in its detail and in the button's hover.
    /// </summary>
    internal const int MaxOptionLabel = 44;

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 3)].TrimEnd() + "...";

    /// <summary>Reviewer text for a card's title or a button label: control characters become spaces, whitespace collapses, and it is cut to <paramref name="max"/>.</summary>
    internal static string Clean(string text, int max)
    {
        var plain = string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c));
        return Cut(System.Text.RegularExpressions.Regex.Replace(plain, @"\s+", " ").Trim(), max);
    }

    /// <summary>
    /// The design card's Answer: <c>review fix</c> with the words the person types, which the card's answer appends to its args. On a card of
    /// several <paramref name="questions"/> the box asks for an answer to each, and says the tags it takes when there are any: a card whose
    /// questions have no options takes no tag, so its box gives no tag as the example (the review of #949).
    /// </summary>
    internal static CardChoice AnswerChoice(string subject, int questions = 1, bool tags = true) => new()
    {
        Label = AnswerLabel, Verb = Verbs.FixPr, Target = subject,
        AsksFor = questions > 1 ? tags ? "Your answer to each question, such as 1A 2B" : "Your answer to each question" : "Your answer",
    };

    /// <summary>
    /// Raises a review's card once: the review keeps which kinds it raised (<see cref="PrReviewRow.Raised"/>, in the journal), so a
    /// card dismissed is never raised again from the same review and head, by a recheck, a sweep or a node restart. Null when this
    /// review raised the kind already.
    /// </summary>
    private CardRow? RaiseOnce(PrRef pr, PrReviewRow review, CardBin bin, string kind, string subject, string title, string? detail, IReadOnlyList<CardChoice>? choices = null, string? summary = null, CardQuestion[]? questions = null, string? questionsAction = null)
    {
        var current = Of(pr) ?? review;
        if (current.Raised.Contains(kind))
        {
            return null;
        }
        var card = state.RaiseCard(bin, kind, subject, title, detail, choices, link: review.Url, summary: summary, questions: questions, questionsAction: questionsAction);
        state.PutPrReview(current with { Raised = [.. current.Raised, kind] });
        return card;
    }

    /// <summary>
    /// Closes the open cards of <paramref name="review"/> when the PR's head is past the commit it read, saying which: a review of a
    /// head that is gone asks nothing of anyone. False when nothing was open or the head is where the review read it. A review of the
    /// new head that follows (<paramref name="newerReviewFollows"/>, a recheck's) leaves the design card for it: that review settles the
    /// question or rings for it again once it is posted, which a card closed here for the head could not say.
    /// </summary>
    public bool CloseCardsPastHead(PrReviewRow review, string head, bool newerReviewFollows = false)
    {
        if (head.Length == 0 || string.Equals(head, review.Head, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        string[] kinds = newerReviewFollows ? [.. ReviewCardKinds.Where(k => k != DesignKind)] : ReviewCardKinds;
        if (!state.Cards(openOnly: true).Any(c => c.Subject == subject && kinds.Contains(c.Kind)))
        {
            return false;
        }
        CloseOvertaken(subject, $"the head moved past {CommitRefs.Short(review.Head)} to {CommitRefs.Short(head)}", kinds);
        return true;
    }

    /// <summary>
    /// Every kind whose choice acts on the PR (the review's own, Merge the PR, the queue's refusal, a fixer round's end, a held fixer's work, a moved head under a fixer, a fixer's push
    /// whose review could not start): once the PR is merged or closed, a press on any of them can only be refused. A design question is
    /// closed with them: a PR that is gone has nothing left for the answer to change. The unreviewed push is about a head newer than the
    /// review's, so only this merged-or-closed read closes it here, never <see cref="CloseCardsPastHead"/>; without it the node's own
    /// press of Review (#1311) would read GitHub on every look for a PR that is gone. A held fixer's work and a moved head ask nothing of a PR
    /// that is gone either (pilot #1514).
    /// </summary>
    private static readonly string[] PrActingCardKinds = [.. ReviewCardKinds, MergeKind, QueueRefusedKind, FixEndedKind, FixerWorkHeldKind, FixHeadMovedKind, PushedUnreviewedKind];

    /// <summary>Closes every <see cref="PrActingCardKinds"/> card of a PR read as merged or closed, naming the state, whether or not its row still names a fixer (pilot #1514).</summary>
    private void ClosePrActingCardsOfGonePr(PrReviewRow review, string subject, string state_)
        => state.CloseCardsThatWentThrough(subject, $"{review.Repo}#{review.Number} is {state_.ToLowerInvariant()}", PrActingCardKinds);

    /// <summary>
    /// Reads GitHub once per PR with a card of theirs open. A PR read as MERGED or CLOSED closes those cards, naming the state, and ends
    /// its review if still open; otherwise the review's cards are closed once the head moved past the reviewed commit.
    /// </summary>
    private async Task CloseCardsOfOvertakenReviewsAsync(CancellationToken cancellationToken)
    {
        // A stamp outlives its PR's cards when they close any other way (answered, dismissed, the head moved): forget those.
        if (!_mergeRead.IsEmpty)
        {
            var live = state.Cards(openOnly: true).Where(c => c.Kind is MergeKind or WaitKind).Select(c => c.Subject).ToHashSet(StringComparer.Ordinal);
            foreach (var stamped in _mergeRead.Keys.Where(k => !live.Contains(k)).ToList())
            {
                _mergeRead.TryRemove(stamped, out _);
            }
        }
        foreach (var review in state.PrReviews().Where(r => r is { Fixer: null } && r.State != PrReviewState.Reviewing))
        {
            var subject = Verbs.PrTarget(review.Repo, review.Number);
            var open = state.Cards(openOnly: true).Where(c => c.Subject == subject && PrActingCardKinds.Contains(c.Kind)).ToList();
            if (open.Count == 0)
            {
                // A reviewed row with no open card of its own and no rule that ends it (no post, its card not closed): GitHub is asked,
                // at most once per MergeReadEvery, unless the PR watch lists the PR open (pilot #1711, Console.Lib#120).
                await EndCardlessReviewIfGoneAsync(review, subject, cancellationToken);
                continue;
            }
            // A Merge card can stand for days: a PR holding only that is read at most every MergeReadEvery, not at every sweep.
            // Any other open card (a review's, a fixer's end) is still read at each sweep, as the head may move under it.
            var now = time.GetUtcNow();
            // The stamp is of these very cards: a new Merge card is never held off by the stamp of one that closed another way.
            var heldCards = string.Join(',', open.Select(c => c.Id));
            if (open.All(c => c.Kind is MergeKind or WaitKind) && _mergeRead.TryGetValue(subject, out var last) && last.Cards == heldCards && now - last.At < MergeReadEvery)
            {
                continue;
            }
            try
            {
                var read = await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken);
                // Stamped after the read, so one that fails is tried again at the next sweep.
                if (open.All(c => c.Kind is MergeKind or WaitKind))
                {
                    _mergeRead[subject] = (heldCards, now);
                }
                if (string.Equals(read.State, "MERGED", StringComparison.OrdinalIgnoreCase) || string.Equals(read.State, "CLOSED", StringComparison.OrdinalIgnoreCase))
                {
                    _mergeRead.TryRemove(subject, out _);
                    await EndGonePrAsync(review, read.State.ToLowerInvariant(), cancellationToken);
                    continue;
                }
                CloseCardsPastHead(review, read.Head);
            }
            catch (FlightException)
            {
                // GitHub not answering is not a reason to close a card: the next sweep looks again.
            }
        }
    }

    /// <summary>The one place that decides "the PR is gone, end the review": its PR-acting cards closed, then the review ended unless it is graced (its delayed sweep ends it).</summary>
    private async Task EndGonePrAsync(PrReviewRow review, string said, CancellationToken cancellationToken)
    {
        var subject = Verbs.PrTarget(review.Repo, review.Number);
        ClosePrActingCardsOfGonePr(review, subject, said);
        if (Of(PrRef.Of(review.Repo, review.Number)) is { State: PrReviewState.Reviewed } current && !_graced.ContainsKey(subject))
        {
            await EndAsync(current, $"the PR is {said}", cancellationToken);
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _goneRead = new(StringComparer.Ordinal);

    private async Task EndCardlessReviewIfGoneAsync(PrReviewRow review, string subject, CancellationToken cancellationToken)
    {
        if (review.State != PrReviewState.Reviewed || review.PostedId is not null || _graced.ContainsKey(subject))
        {
            return;
        }
        if (review.Card is { } card && state.Cards().Any(c => c.Id == card && c.State == CardState.Closed))
        {
            return;
        }
        if (state.PullRequests() is { } listed && listed.PullRequests.Any(p => p.Number == review.Number && string.Equals(p.Repo, review.Repo, StringComparison.OrdinalIgnoreCase)))
        {
            _goneRead.TryRemove(subject, out _);
            return;
        }
        var now = time.GetUtcNow();
        if (_goneRead.TryGetValue(subject, out var last) && now - last < MergeReadEvery)
        {
            return;
        }
        // Stamped before the read, so a read that keeps failing is tried once per MergeReadEvery, not on every sweep.
        _goneRead[subject] = now;
        try
        {
            var read = await github.PullRequestOfAsync(review.Repo, review.Number, cancellationToken);
            if (string.Equals(read.State, "MERGED", StringComparison.OrdinalIgnoreCase) || string.Equals(read.State, "CLOSED", StringComparison.OrdinalIgnoreCase))
            {
                _goneRead.TryRemove(subject, out _);
                await EndGonePrAsync(review, read.State.ToLowerInvariant(), cancellationToken);
            }
        }
        catch (FlightException)
        {
            // Not answering is not an end: the next sweep reads again.
        }
    }
}
