using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>How a PR review's design questions are answered and settled (split from the fixer rounds).</summary>
public sealed partial class PrReviews
{
    /// <summary>
    /// What a design question was answered with: the choice taken, why, and who took it (null when it is not known). The settled notice
    /// names the choice and the reason, whichever way the answer came: the card, the watchtower's review fix, the PR's conversation or the node.
    /// </summary>
    private sealed record DesignChoice(string Choice, string Reason, string? By = null);

    /// <summary>The words of the settled notice's cause for an answer: <c>answered by &lt;who&gt; with &lt;choice&gt;: &lt;what followed&gt;</c>, as far as it is known.</summary>
    private static string AnsweredCause(DesignChoice? chose, string followed) =>
        chose is null ? $"answered: {followed}"
            : $"answered{(chose.By is { Length: > 0 } by ? $" by {by}" : "")} with {Clean(chose.Choice, 80)}: {followed}";

    /// <summary>
    /// Downgrades the open design card of a PR to a Handled notice naming what settled it (the PR merged or closed, the question
    /// answered, a later review that decides it or no longer asks it, a flight that follows it landed); false when no design card is
    /// open. A settled question rings no more, and the watchtower, which reads the open cards, never asks about it. When the choice
    /// is known (<paramref name="chose"/>) the notice names it and why; <paramref name="closing"/> says what is left in place of the
    /// default line, for a question that was settled without a fix under way.
    /// </summary>
    private bool SettleDesign(string repo, int number, string cause, string? link, string? underway = null, DesignChoice? chose = null, string? closing = null)
    {
        var subject = Verbs.PrTarget(repo, number);
        if (!state.Cards(openOnly: true).Any(c => c.Kind == DesignKind && c.Subject == subject))
        {
            return false;
        }
        state.CloseCardsAbout(subject, $"settled: {cause}", DesignKind);
        var ending = closing ?? (underway is null
            ? "The card stopped ringing; nothing is left to answer."
            : $"The card stopped ringing: the question is answered and a fix is under way ({underway}).");
        var named = chose is null ? "" : $"Chosen: {Clean(chose.Choice, 300)}\nWhy: {Clean(chose.Reason, 600)}\n";
        state.RaiseCard(CardBin.Handled, DesignSettledKind, subject, $"{repo}#{number}: the design question is settled, {cause}", named + ending, link: link);
        return true;
    }

    /// <summary>
    /// The choice the PR's stored answer stands for, read off the decision recorded for it (who chose and why); the answer alone when none
    /// is recorded yet, as for one given while the fixer waited for a free slot. Null when no answer is stored.
    /// </summary>
    private DesignChoice? StoredChoice(PrReviewRow review)
    {
        if (review.DesignAnswer is not { Length: > 0 } stored)
        {
            return null;
        }
        var target = Verbs.PrTarget(review.Repo, review.Number);
        var said = stored.Trim();
        var recorded = state.Decisions(kind: DecisionKinds.Design).LastOrDefault(d => d.Subject == target && d.Choice == said);
        return recorded is null
            ? new DesignChoice(stored, "it was answered before the fixer could start", null)
            : new DesignChoice(stored, recorded.Reason.Length > 0 ? recorded.Reason : "answered", recorded.By.Length > 0 ? recorded.By : null);
    }

    /// <summary>The name an answer given by the PR's conversation carries, as the person's or the node's own do.</summary>
    private const string CommentWho = "the PR's comment";

    /// <summary>Why an answer was taken, in words: the node's decision says its own reason; the others say who answered and how.</summary>
    private static string AnswerReason(DesignDecided? decision, string? who, bool autopilot) =>
        decision is not null ? decision.Reason
        : who == CommentWho ? "the PR's author, or the controller, answered it in a comment on the PR"
        : autopilot ? $"the watchtower answered it with review fix ({who})"
        : $"{who} answered it, on the card or with review fix";

    /// <summary>
    /// Looks at each PR with a design card open and downgrades it when the PR is merged or closed, when a flight that names it as its
    /// follow-up has landed, or when the PR's conversation holds the answer. An open PR nobody has answered keeps ringing.
    /// </summary>
    private async Task SettleDesignCardsAsync(CancellationToken cancellationToken)
    {
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind == DesignKind).ToList())
        {
            if (PrRef.Parse(card.Subject) is not { } pr || Of(pr) is not { } review)
            {
                continue;
            }
            try
            {
                var read = await github.PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken);
                if (!string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase))
                {
                    SettleDesign(pr.Repo, pr.Number, $"{pr} is {read.State.ToLowerInvariant()}", review.Url);
                    continue;
                }
                if (LandedFollowUp(pr) is { } landed)
                {
                    SettleDesign(pr.Repo, pr.Number, $"{landed.Code} landed as its follow-up", review.Url);
                    continue;
                }
                if (await AnswerCommentAsync(pr, review, cancellationToken) is { Length: > 0 } comment)
                {
                    await ActOnCommentAnswerAsync(pr, review, comment, cancellationToken);
                }
            }
            catch (FlightException)
            {
                // GitHub not answering settles nothing: the next sweep looks again.
            }
        }
    }

    /// <summary>
    /// A comment on the PR answered the design question: it goes the way the card's Answer goes. A fixer already on, one held for a slot
    /// or an answer already stored starts nothing more; a start that fails leaves the failed-start card, not a settled notice.
    /// </summary>
    private async Task ActOnCommentAnswerAsync(PrRef pr, PrReviewRow review, string comment, CancellationToken cancellationToken)
    {
        var target = Verbs.PrTarget(pr.Repo, pr.Number);
        var flight = FlightOf(pr);
        // A stored answer alone proves nothing: it is stored before the start, so a start that failed leaves it set. Only a fixer on or queued counts.
        // A review waiting for a slot is no fixer: only a queued fixer has taken the answer.
        var fixerQueued = _queued.TryGetValue(target, out var queued) && queued.Fix;
        if (flight is null && (review.Fixer is not null || fixerQueued))
        {
            var by = review.Fixer is { } fixer ? $"{fixer} is making the changes the answer calls for" : "the fixer waits for a free Opus slot and starts with the answer";
            // The answer already acted on is the stored one (a card's, say); the comment is the choice only when none is stored.
            var acted = StoredChoice(review) ?? new DesignChoice(comment, AnswerReason(null, CommentWho, false), CommentWho);
            SettleDesign(pr.Repo, pr.Number, "the PR's conversation answers it", review.Url, by, acted);
            return;
        }
        try
        {
            await ActOnAnswerAsync(pr, review, comment, CommentWho, null, false, null, cancellationToken);
        }
        catch (ReviewedHeadMovedException) when (flight is null)
        {
            ReviewMovedHeadLater(pr);
            return;
        }
        catch (FlightException ex) when (flight is null && ex is not AnnouncedFlightException)
        {
            RaiseOnce(pr, review, CardBin.ForYou, FixFailedKind, target, $"{pr}: the fixer could not start: {LegCommander.OneLine(ex.Message)}", ex.Message,
                [new CardChoice { Label = "Start the fixer again", Verb = Verbs.FixPr, Target = target }]);
            return;
        }
        catch (NoFixerNeededException ex) when (flight is null)
        {
            await SayNoFixerNeededAsync(ex);
            return;
        }
        catch (AnnouncedFlightException) when (flight is null)
        {
            // The refusal raised its own card (an author-held branch, say): a second FixFailed card would ring twice.
            return;
        }
        // Say only what is true: a fixer running, one queued for a slot, or the flight's leg sent round.
        var now = Of(pr) ?? review;
        var how = flight is not null ? "the flight's last leg goes round with the answer"
            : now.Fixer is { } started ? $"{started} is making the changes the answer calls for"
            : _queued.TryGetValue(target, out var waiting) && waiting.Fix ? "the fixer waits for a free Opus slot and starts with the answer"
            : null;
        if (how is null) return;
        SettleDesign(pr.Repo, pr.Number, "the PR's conversation answers it", review.Url, how, new DesignChoice(comment, AnswerReason(null, CommentWho, false), CommentWho));
    }

    /// <summary>A landed flight in the PR's repo whose title names the PR (<c>#n</c>) and that is not the PR's own flight, or null.</summary>
    private FlightRow? LandedFollowUp(PrRef pr)
    {
        var own = FlightOf(pr);
        var named = new System.Text.RegularExpressions.Regex($@"#{pr.Number}\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        // Only a flight that landed after the review was posted can have followed it up; one that landed before answered nothing.
        var asked = Of(pr) is { } review ? review.PostingAt ?? review.FinishedAt ?? review.StartedAt : (DateTimeOffset?)null;
        return state.Flights().FirstOrDefault(f => f.State == FlightState.Landed && f.Code != own?.Code
            && f.LandedAt is { } landedAt && (asked is null || landedAt > asked)
            && (string.Equals(f.Repo, pr.Name, StringComparison.OrdinalIgnoreCase) || string.Equals(f.Repo, pr.Repo, StringComparison.OrdinalIgnoreCase))
            && named.IsMatch(f.Title ?? ""));
    }

    /// <summary>The prefix that marks a finding as a question of design, not a defect to fix.</summary>
    public const string DesignPrefix = "design:";

    private static bool IsDesign(PrFinding finding) => ReviewPoints.AfterNotBlocking(finding.Body).StartsWith(DesignPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A question the criteria do not settle on a PR no flight owns gets one more read before it rings (pilot #1855): the review is marked
    /// <c>DesignReads = 1</c> and the sweep starts a fresh reviewer briefed to settle it once this review has ended. True when the question is held
    /// for that read. Not a fix round: <c>FixRound</c> and <c>FixRoundsAllowed</c> stay as they are.
    /// </summary>
    private async Task<bool> HoldForSecondReadAsync(PrRef pr, PrReviewRow review, FlightRow? flight, CancellationToken cancellationToken)
    {
        if (flight is not null || review.DesignAnswer is not null || review.DesignReads == 2)
        {
            return false;
        }
        if (review.DesignReads != 1)
        {
            var asked = review.PostingAt ?? review.FinishedAt ?? review.StartedAt;
            var held = state.UpdatePrReview(review, row => row with { DesignReads = 1, DesignAskedAt = asked }) ?? review with { DesignReads = 1, DesignAskedAt = asked };
            // The status says so now, not only once the reviewer starts: the verdict's own status (failure, or success for a comment) would stand until then.
            var (status, description) = StatusOf(held);
            await SetStatusAsync(held, status, description, review.Url, cancellationToken);
        }
        await Error.WriteLineAsync($"pr reviews: {pr}'s review at {CommitRefs.Short(review.Head)} asks a design question with no single reaching option; a second read settles it before the owner is rung");
        return true;
    }

    /// <summary>
    /// What the design card says of the two reads of its question (pilot #1855): the second read could not start and why, or that two reviews could not
    /// settle it, with each option the first review gave and what it missed (the card's lines above are the last review's). Empty for a question that rings after one review.
    /// </summary>
    private string SecondReadWords(PrRef pr, PrReviewRow review)
    {
        if (_secondReadFailed.TryGetValue(Verbs.PrTarget(pr.Repo, pr.Number), out var why))
        {
            return $"\nThe second read of this question could not start ({why}), so it rings on the first review's words alone.";
        }
        if (review.DesignReads != 2)
        {
            return "";
        }
        var rounds = review.Rounds ?? [];
        var last = rounds.Length == 0 ? 0 : rounds.Max(r => r.Round);
        var first = ReviewPoints.OpenQuestions([.. rounds.Where(r => r.Round < last)])
            .Select(p => PrFinding.Parse(p.Text) is { } finding ? DesignQuestion.Parse(finding) : null).OfType<DesignQuestion>().ToList();
        if (first.Count == 0)
        {
            return "\nTwo reviews could not settle this question: the first review asked it, and a second read of it left it open.";
        }
        // Only what the first review wrote: a finding written the old way says nothing of what its options miss, and one may give no option at all.
        var (asked, above) = first.Any(q => q.Options.Any(o => o.Misses is not null)) ? ("The first review's options, with what it said they miss", "The second read's are the options above.")
            : first.Any(q => q.Options.Count > 0) ? ("The first review's options", "The second read's are the options above.")
            : ("The first review asked", "The second read's words are above.");
        return $"\nTwo reviews could not settle this question. {asked}:\n{DesignDetail(first)}\n{above}";
    }

    /// <summary>The Ring card of a review that asks for changes while no fixer works on the PR: the report, the findings and why none runs (pilot #527).</summary>
    public const string NoFixerKind = "pr-review-no-fixer";

    /// <summary>
    /// Rings the owner with the review's report and findings and the reason no fixer runs. Once per review (<see cref="RaiseOnce"/>), so a
    /// dismissal sticks. It is never closed as handled: it closes only when its cause is gone, saying which (the head moved, a newer
    /// review, a fixer started), as <see cref="ReviewCardKinds"/> and <c>StartFixerAsync</c> do.
    /// </summary>
    public void RingNoFixer(PrRef pr, PrReviewRow review, string why)
    {
        // A review that raised its own card for this reason (design, cap, offer, failed start) is not rung a second time; nor is a design
        // question waiting for its second read (pilot #1855), which rings after it if it is still open.
        var current = Of(pr) ?? review;
        // A stated end or a claim at this head says nothing is to be done here now: nothing rings (pilot #2100).
        if (WhyNoFixerAtHead(current) is not null)
        {
            return;
        }
        if (current is { DesignReads: 1, DesignAnswer: null } || current.Raised.Any(k => k is DesignKind or FixCappedKind or FixOfferKind or FixFailedKind))
        {
            return;
        }
        RaiseNoFixer(pr, review, Verbs.PrTarget(pr.Repo, pr.Number), why);
    }

    private void RaiseNoFixer(PrRef pr, PrReviewRow review, string subject, string why) =>
        RaiseOnce(pr, review, CardBin.Ring, NoFixerKind, subject, review.Verdict == "changes" ? $"{pr}: the review asks for changes, and no fixer works on it" : $"{pr}: the review asks a question, and no fixer works on it",
            $"No fixer started: {why}.\n{(review.Report ?? "").Trim()}\n{string.Join('\n', review.Findings.Select(f => f.ToString()))}".TrimEnd());
}
