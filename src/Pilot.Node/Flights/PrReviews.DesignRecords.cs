using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>What a design answer leaves behind: its recorded decision, and the comment that gave it.</summary>
public sealed partial class PrReviews
{
    // A question of design answered, once: the findings asked, the options the design card offered (its choices that are not the free
    // Answer), the option picked or the free text, and the words as the reason. On a flight's PR the flight is the subject. A card of
    // several questions has one button for all their recommended answers, so its options are the reviewer's, each question's by its choice.
    private Task RecordDesignAsync(PrRef pr, FlightRow? flight, PrReviewRow review, CommandRequest command, string? given, string words, CancellationToken cancellationToken)
    {
        var target = Verbs.PrTarget(pr.Repo, pr.Number);
        var questions = review.Findings.Select(DesignQuestion.Parse).OfType<DesignQuestion>().ToList();
        var options = questions.Count > 1 ? DesignQuestion.OptionLabels(questions) : state.Cards().Where(c => c.Kind == DesignKind && c.Subject == target)
            // The option's words are the answer its button sends: the label is only its letter (Pick option A).
            .SelectMany(c => c.Choices).Where(c => c.AsksFor is null).Select(c => c.Args.FirstOrDefault() ?? c.Label).Distinct().ToArray();
        var byKind = command.Autopilot ? DecisionByKinds.NodeRules
            : command.PersonsWord is not null || Standing.Of(command, state, "").Kind == StandingKind.Person ? DecisionByKinds.Person
            : DecisionByKinds.Node;
        return PostDesignDecisionAsync(pr, flight, review, given, command.Who, byKind, words.Length > 0 ? words : "the author's answer on the PR", options, cancellationToken);
    }

    // The same record with no command behind it: the node took the option that reaches the criteria, so nothing was pressed or typed.
    // With no design card to read the options off, they are the reviewer's own, each question's options by their choice.
    private Task RecordDesignAsync(PrRef pr, FlightRow? flight, PrReviewRow review, string? given, string? by, string byKind, string reason, CancellationToken cancellationToken) =>
        PostDesignDecisionAsync(pr, flight, review, given, by, byKind, reason,
            DesignQuestion.OptionLabels(review.Findings.Select(DesignQuestion.Parse).OfType<DesignQuestion>()), cancellationToken);

    private async Task PostDesignDecisionAsync(PrRef pr, FlightRow? flight, PrReviewRow review, string? given, string? by, string byKind, string reason, string[] options, CancellationToken cancellationToken)
    {
        var target = Verbs.PrTarget(pr.Repo, pr.Number);
        var answer = (given ?? "").Trim();
        var decision = state.RecordDecision(flight is null ? target : Verbs.FlightTarget(flight.Code), DecisionKinds.Design,
            string.Join('\n', review.Findings.Where(IsDesign).Select(f => f.ToString())), options, answer.Length > 0 ? answer : "answered",
            by ?? "", byKind, reason);
        // Off the state lock; a comment that cannot be posted is a card, never a failed answer.
        await new DesignDecisionMirror(state, github).PostAsync(decision, pr, flight, TrackedClone(pr) ?? review.ClonePath, cancellationToken);
    }

    /// <summary>
    /// The answer a PR's conversation gives a review's design question: the newest comment by gh's login, or by the PR's author where they
    /// have a say in the repo (<see cref="RepoVoices"/>), made after the review was posted (or finished), or null.
    /// </summary>
    private async Task<string?> AnswerCommentAsync(PrRef pr, PrReviewRow review, CancellationToken cancellationToken)
    {
        // A question held for a second read is answered by a comment since the FIRST review's post, not the second read's own start or post (pilot #1855).
        var since = review.DesignAskedAt ?? review.PostingAt ?? review.FinishedAt ?? review.StartedAt;
        var login = await github.LoginAsync(cancellationToken);
        var comments = await github.PrCommentsAsync(TrackedClone(pr) ?? review.ClonePath, pr.Number, cancellationToken);
        return comments
            .Where(c => c.CreatedAt > since && c.Body.Trim().Length > 0 && !c.Body.StartsWith(PrRecheck.CommentMark, StringComparison.Ordinal)
                && (string.Equals(c.Author, login, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.Author, review.Author, StringComparison.OrdinalIgnoreCase) && RepoVoices.HaveASay(c.Association)))
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => c.Body.Trim())
            .FirstOrDefault();
    }
}
