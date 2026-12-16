using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// What a flight's review leaves on its PR on GitHub (#222): the reviewer's report as a COMMENT review, once per
/// go-around; the <see cref="PilotMarks.StatusContext"/> commit status on the head the reviewer read; and the one
/// <c>pilot:</c> label. The node runs on the person's own gh token and that person opens the flight PRs, so GitHub takes no
/// approval or request for changes from it: the verdict goes in the status and the label, the findings in the comment.
/// Each write is kept on the flight's <see cref="ReviewRow"/> once it is made. One GitHub refuses raises a For-you card and
/// the flight goes on; its row says what is still to set, and <see cref="ApplyAsync"/> sets it at the node's next look.
/// </summary>
internal sealed class PrMarks(NodeState state, IGitHub github, NodeOptions options)
{
    /// <summary>The For-you card said when GitHub refused a mark on a flight's PR.</summary>
    public const string RefusedKind = "pr-marks-refused";

    /// <summary>GitHub keeps a status description to 140 characters.</summary>
    private const int DescriptionLength = 140;

    // Marks are written outside the commander's lock (PIL338), so a flight's are serialised here instead: two looks at one flight
    // must not both post its review comment, which is never posted twice. Each write to the flight's row is one atomic step.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    private async Task<T> OneAtATimeAsync<T>(string code, Func<Task<T>> run)
    {
        var gate = _gates.GetOrAdd(code, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            return await run();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The PR's head as GitHub has it now: what a review is about to read. Null when there is no PR or GitHub would not say.</summary>
    public async Task<string?> HeadAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        if (flight.PullRequest is null)
        {
            return null;
        }
        try
        {
            return await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken) is { Head: { Length: > 0 } head } ? head : null;
        }
        catch (Exception ex) when (Failed(ex, cancellationToken))
        {
            // Read again by ApplyAsync while the review still reads.
            return null;
        }
    }

    /// <summary>
    /// Makes the PR say what the flight's review says, writing only what is not written yet: the review comment once its
    /// verdict is in, the status on the reviewed head, the label. A write GitHub refuses is kept on the row and carded once.
    /// </summary>
    public Task ApplyAsync(string code, CancellationToken cancellationToken) =>
        OneAtATimeAsync(code, async () =>
        {
            await ApplyOneAsync(code, cancellationToken);
            return 0;
        });

    private async Task ApplyOneAsync(string code, CancellationToken cancellationToken)
    {
        if (Of(code) is not { PullRequest: { } number, Review: { } started } flight)
        {
            return;
        }
        var subject = Verbs.FlightTarget(code);
        var refused = new List<string>();

        async Task Try(string what, Func<Task> write)
        {
            try
            {
                await write();
            }
            catch (Exception ex) when (Failed(ex, cancellationToken))
            {
                refused.Add($"{what}: {ex.Message}");
            }
        }

        // The head the reviewer reads, if the node could not say it when the review started and the review still reads.
        var head = started.ReviewedHead;
        if (head is null && started.State == ReviewState.Reviewing)
        {
            head = await HeadAsync(flight, cancellationToken);
            if (head is not null)
            {
                Update(code, r => r with { ReviewedHead = head });
            }
        }

        // The comment first, so the status links to it.
        if (started is { State: not ReviewState.Reviewing, ReviewUrl: null, Report: { Length: > 0 } })
        {
            await Try("the review comment", async () =>
            {
                var url = await PostAsync(flight, started, head, cancellationToken);
                Update(code, r => r with { ReviewUrl = url });
            });
        }

        var review = Of(code)?.Review ?? started;
        var (statusState, label) = Intended(review, state.Legs(code));
        // A comment posted only now is what the status links to: it is set again with the link, whatever state it stands at.
        var linked = started.ReviewUrl is null && review.ReviewUrl is not null;
        if (head is not null && (review.StatusState != statusState || linked))
        {
            await Try($"the {PilotMarks.StatusContext} status", async () =>
            {
                await github.SetCommitStatusAsync(flight.RepoPath, head, statusState, Description(review, head), review.ReviewUrl ?? flight.PullRequestUrl, cancellationToken);
                Update(code, r => r with { StatusState = statusState });
            });
        }
        if (review.Label != label)
        {
            await Try($"the label {label}", async () =>
            {
                await github.SetPilotLabelAsync(flight.RepoPath, number, label, cancellationToken);
                Update(code, r => r with { Label = label });
            });
        }

        var why = refused.Count > 0 ? string.Join("; ", refused) : null;
        var before = Of(code)?.Review?.MarksWhy;
        if (before != why)
        {
            Update(code, r => r with { MarksWhy = why });
        }
        if (why is null)
        {
            state.CloseCardsAbout(subject, "set on GitHub", RefusedKind);
        }
        else if (why != before)
        {
            state.CloseCardsAbout(subject, "refused again", RefusedKind);
            state.RaiseCard(CardBin.Handled, RefusedKind, subject, $"GitHub refused a mark on {code}'s PR #{number}: {LegCommander.OneLine(why)}",
                $"{why}. The review itself stands; the node sets what is missing at its next look at the PR.", link: flight.PullRequestUrl);
        }
    }

    /// <summary>
    /// What the node's look at an open PR found, <paramref name="pr"/> as GitHub has it now and <paramref name="queued"/> whether
    /// it waits in the merge queue: the label its own state calls for (conflicts, queued) set through <see cref="ApplyAsync"/>,
    /// so a refusal is a card and a retry like any other mark; and the PR's head and <c>pilot:</c> label as GitHub has them,
    /// kept on the flight with where they disagree with what the node set or read.
    /// </summary>
    public Task NoteAsync(string code, PullRequest pr, bool queued, CancellationToken cancellationToken) =>
        OneAtATimeAsync(code, async () =>
        {
            await NoteOneAsync(code, pr, queued, cancellationToken);
            return 0;
        });

    private async Task NoteOneAsync(string code, PullRequest pr, bool queued, CancellationToken cancellationToken)
    {
        if (Of(code) is not { PullRequest: { } number, Review: { } review } || number != pr.Number || pr.State != "OPEN")
        {
            return;
        }
        var standing = pr.Mergeable == "CONFLICTING" ? PilotMarks.Conflicts
            : queued ? PilotMarks.Queued
            // GitHub still works out whether it merges after a push: a conflict stands until it says otherwise.
            : review.LabelOverride == PilotMarks.Conflicts && pr.Mergeable != "MERGEABLE" ? PilotMarks.Conflicts
            : null;
        if (review.LabelOverride != standing)
        {
            Update(code, r => r with { LabelOverride = standing });
            // A write still refused is set by the retry at the next look, with this label in it.
            if (review.MarksWhy is null)
            {
                await ApplyOneAsync(code, cancellationToken);
            }
            // What GitHub said is older than what was just written: it is read again at the next look.
            return;
        }
        if (Of(code) is not { Review: { } now } flight)
        {
            return;
        }

        // The node's own state label only: a label a person sets (pilot: recheck, priority, hold…) is an ask the node reads, never drift
        // to set back; counting it here made the correction below take a person's pilot: recheck off before the recheck read it.
        var label = pr.Labels is null ? null
            : string.Join(", ", pr.Labels.Where(l => l.StartsWith(PilotMarks.LabelPrefix, StringComparison.Ordinal) && !PilotMarks.ReadFromPeople.Contains(l))) is { Length: > 0 } text ? text : null;
        var disagrees = new List<string>();
        // A person's pilot: recheck on the PR is an ask the recheck takes and clears: the label is not set back under it, as the write
        // would drop the ask before the recheck read it. The next look, once the recheck has acted, sets what still differs.
        var asked = pr.Labels?.Contains(PilotMarks.Recheck) == true;
        if (pr.Labels is not null && now is { Label: { } set, MarksWhy: null } && label != set && !asked)
        {
            // ApplyOneAsync writes the label only when the row's Label differs from the intended one, so a label changed on GitHub
            // afterwards (a pass with notes left at pilot: changes, PIL795) would stand for good: it is set again here, and said.
            var said = label is null ? $"{set} was removed on GitHub" : $"{set} is {label} on GitHub";
            Update(code, r => r with { Label = null });
            await ApplyOneAsync(code, cancellationToken);
            if (Of(code)?.Review is { Label: { } mended, MarksWhy: null } && mended == set)
            {
                LogCorrection(code, $"{said}; set again");
                label = set;
            }
            else
            {
                disagrees.Add(said);
            }
        }
        if (now.ReviewedHead is { } read && pr.Head.Length > 0 && pr.Head != read)
        {
            disagrees.Add($"the head moved to {CommitRefs.Short(pr.Head)} since the review read {CommitRefs.Short(read)}");
        }
        var why = disagrees.Count > 0 ? string.Join("; ", disagrees) : null;
        var head = pr.Head.Length > 0 ? pr.Head : null;
        var seen = pr.Labels is null ? flight.GitHubLabel : label;
        if (flight.GitHubHead != head || flight.GitHubLabel != seen || flight.GitHubDisagrees != why || flight.GitHubDraft != pr.Draft)
        {
            state.UpdateFlight(code, f => f with { GitHubHead = head, GitHubLabel = seen, GitHubDisagrees = why, GitHubDraft = pr.Draft });
        }
    }

    /// <summary>
    /// A recheck's closing label for a flight (PIL1898), chosen and written inside the flight's gate so a start that records a round's worker
    /// meanwhile, or the marks' own write, cannot be passed by a stale choice: the verdict's label by <see cref="VerdictLabel"/>, written even
    /// when the row already holds it (the <c>pilot: recheck</c> label has to come off) and kept on the row. With no review that holds a
    /// verdict the recheck label is taken off. A refused write throws, as the recheck's own write did.
    /// </summary>
    public Task SetVerdictLabelAsync(string code, string path, int number, CancellationToken cancellationToken) =>
        OneAtATimeAsync(code, async () =>
        {
            if (Of(code) is { Review: { State: ReviewState.Passed or ReviewState.Changes or ReviewState.Reviewing } review })
            {
                var label = VerdictLabel(review, state.Legs(code));
                await github.SetPilotLabelAsync(path, number, label, cancellationToken);
                Update(code, r => r with { Label = label });
            }
            else
            {
                await github.RemoveLabelAsync(path, number, PilotMarks.Recheck, cancellationToken);
            }
            return 0;
        });

    /// <summary>The verb of the black-box line that records a label the node set back after GitHub showed another.</summary>
    public const string LabelCorrectedVerb = "label-corrected";

    // The black box is the node's record of who did what: the node's own correction goes in it as a command result, whose why says what was found.
    private void LogCorrection(string code, string why) =>
        state.Complete(new CommandRequest { Verb = LabelCorrectedVerb, Target = Verbs.FlightTarget(code), Who = "node", Why = why }, error: null);

    /// <summary>Sets what a refused write left, for every flying flight whose row says it is still to do.</summary>
    public async Task RetryAsync(CancellationToken cancellationToken)
    {
        foreach (var flight in state.Flights().Where(f => f is { State: FlightState.Flying, Review.MarksWhy: not null }))
        {
            await ApplyAsync(flight.Code, cancellationToken);
        }
    }

    /// <summary>
    /// The status state and the label a review stands at, with <paramref name="legs"/> the flight's legs: its verdict's (<see cref="VerdictLabel"/>),
    /// or the one its PR's state calls for in place of it.
    /// </summary>
    internal static (string State, string Label) Intended(ReviewRow review, IEnumerable<LegRow> legs)
    {
        var status = review.State switch
        {
            ReviewState.Passed => "success",
            ReviewState.Changes => "failure",
            _ => "pending",
        };
        // The verdict stays in the status; the label says what the PR is doing now.
        return (status, review.LabelOverride ?? VerdictLabel(review, legs));
    }

    /// <summary>
    /// The one rule for the label a flight's review calls for, wherever it is set (the review's own marks, a recheck, the correction of a label
    /// changed by hand): reviewing while it reads; once its verdict is in, <see cref="PilotMarks.Fixing"/> while a leg of the flight is planned or
    /// flying (a review-notes leg after a pass with notes, a leg sent round with the findings), as the PR changes again before it merges (#1436:
    /// #1430 read passed while its review-notes leg made the fixes); else the verdict's, passed or changes. For a pass, a leg that was already
    /// flying when it was given does not count: a PR review's approve passes the flight over a fix round under way (PIL483). A changes verdict
    /// a leg finished after reads <see cref="PilotMarks.Addressed"/>: the node's own record says the findings were answered, and no review has
    /// read the answer yet (#469). A push that is no leg's (a base merged in, a rebase) finishes no leg, so it leaves the label as it was.
    /// </summary>
    internal static string VerdictLabel(ReviewRow review, IEnumerable<LegRow> legs) => review.State switch
    {
        ReviewState.Changes when legs.Any(l => l.State is LegState.Planned or LegState.Flying) => PilotMarks.Fixing,
        ReviewState.Changes when legs.Any(l => l.State == LegState.Done && AnsweredSince(l, review)) => PilotMarks.Addressed,
        ReviewState.Passed when legs.Any(l => l.State == LegState.Planned || l.State == LegState.Flying && FlownSince(l, review)) => PilotMarks.Fixing,
        ReviewState.Passed => PilotMarks.Passed,
        ReviewState.Changes => PilotMarks.Changes,
        _ => PilotMarks.Reviewing,
    };

    /// <summary>Whether <paramref name="leg"/> finished at or after <paramref name="review"/>'s verdict; both times must be known.</summary>
    internal static bool AnsweredSince(LegRow leg, ReviewRow review) =>
        leg.FinishedAt is { } finished && review.FinishedAt is { } verdict && finished >= verdict;

    /// <summary>Whether <paramref name="leg"/> started flying after <paramref name="review"/>'s verdict (or either time is not known).</summary>
    private static bool FlownSince(LegRow leg, ReviewRow review) => review.FinishedAt is not { } verdict || leg.StartedAt is not { } started || started >= verdict;

    internal static string Description(ReviewRow review, string head)
    {
        var text = review.State switch
        {
            ReviewState.Passed => $"passed at {CommitRefs.Short(head)}",
            ReviewState.Changes => $"changes: {FirstFinding(review.Report)}",
            _ => review.GoAround > 0 ? $"reviewing, go-around {review.GoAround}" : "reviewing",
        };
        return text.Length <= DescriptionLength ? text : text[..(DescriptionLength - 1)] + "…";
    }

    /// <summary>The first line of a report that says something, without a list marker.</summary>
    internal static string FirstFinding(string? report) =>
        (report ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.TrimStart('-', '*', '#', ' ', '\t')).FirstOrDefault(l => l.Length > 0) ?? "see the review";

    /// <summary>The review as a COMMENT review of the PR, one per go-around; its page. Never posted twice: a post that went and never said back is not retried.</summary>
    private async Task<string> PostAsync(FlightRow flight, ReviewRow review, string? head, CancellationToken cancellationToken)
    {
        var repo = RepoOf(flight.PullRequestUrl)
            ?? throw new FlightException($"{flight.Code}'s PR page {flight.PullRequestUrl ?? "(none)"} does not say which repo it is on");
        var pullNumber = flight.PullRequest ?? throw new FlightException($"{flight.Code} has no PR to post its review on");
        var shown = review.State == ReviewState.Passed ? "passed" : "asks for changes";
        var body = $"**pilot's review {(review.GoAround > 0 ? $"(go-around {review.GoAround}) " : "")}{shown}**{(head is { Length: > 0 } ? $" on `{CommitRefs.Short(head)}`" : "")}\n\n{(review.Report ?? "").Trim()}";
        var path = Path.Combine(Path.GetFullPath(options.DataFolder), "reviews", "flights", $"{flight.Code}-{review.GoAround}-{review.State.ToString().ToLowerInvariant()}.json");
        Directory.CreateDirectory(PathFolder.Of(path));
        await File.WriteAllBytesAsync(path, Payload(head, body), cancellationToken);
        try
        {
            return (await github.PostReviewAsync(repo, pullNumber, path, cancellationToken)).Url;
        }
        catch (FlightException)
        {
            throw;
        }
        catch (InvalidOperationException ex)
        {
            // gh said it posted and did not say which: it is on the PR, so it is not posted again.
            Update(flight.Code, r => r with { ReviewUrl = flight.PullRequestUrl });
            throw new FlightException($"the review went to GitHub and did not come back ({ex.Message}); it is not posted again");
        }
    }

    /// <summary>A COMMENT review on <paramref name="head"/> with no inline comments: the report is its body.</summary>
    internal static byte[] Payload(string? head, string body)
    {
        using var buffer = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(buffer, new System.Text.Json.JsonWriterOptions
               {
                   Indented = true,
                   Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
               }))
        {
            writer.WriteStartObject();
            if (head is { Length: > 0 })
            {
                writer.WriteString("commit_id", head);
            }
            writer.WriteString("event", "COMMENT");
            writer.WriteString("body", body);
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    /// <summary><c>owner/name</c> from a PR page, <c>https://github.com/owner/name/pull/7</c>; null when it is not one.</summary>
    internal static string? RepoOf(string? pullRequestUrl) =>
        Uri.TryCreate(pullRequestUrl, UriKind.Absolute, out var uri) && uri.Segments.Select(s => s.Trim('/')).Where(s => s.Length > 0).ToArray() is [var owner, var name, "pull", ..]
            ? $"{owner}/{name}"
            : null;

    private FlightRow? Of(string code) => state.Flights().FirstOrDefault(f => f.Code == code);

    private void Update(string code, Func<ReviewRow, ReviewRow> change)
    {
        state.UpdateFlight(code, flight => flight.Review is { } review ? flight with { Review = change(review) } : null);
    }

    // A write that failed is the flight's card, never its failure; only the node stopping is let through.
    private static bool Failed(Exception ex, CancellationToken cancellationToken) =>
        ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested;
}
