using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>
/// A review of any PR on GitHub, not only a flight's (#113): a fresh reviewer, <c>&lt;machine&gt;-review-&lt;repo&gt;-&lt;n&gt;</c>,
/// reads the PR in a worktree of its own pinned at the PR's head, in a clone of the repo under the node's repo roots or in
/// the node's clone cache, and gives a verdict, which a card carries to the controller. The worktree goes when that card
/// closes.
/// </summary>
public sealed record PrReviewRow
{
    /// <summary>The repo on GitHub, <c>owner/name</c>, as GitHub spells it.</summary>
    public required string Repo { get; init; }

    public required int Number { get; init; }

    /// <summary>The PR's title, as GitHub had it when the review started.</summary>
    public string? Title { get; init; }

    /// <summary>The PR's author's login: on one's own PR GitHub takes a comment, never an approval or a request for changes.</summary>
    public string? Author { get; init; }

    /// <summary>The PR's page.</summary>
    public required string Url { get; init; }

    /// <summary>The branch it goes into, as GitHub names it (<c>main</c>).</summary>
    public required string Base { get; init; }

    /// <summary>The head commit the review is pinned at: the PR's head when it started, whatever is pushed after.</summary>
    public required string Head { get; init; }

    /// <summary>The clone the worktree is made in: one under the repo roots, or the node's own in its clone cache.</summary>
    public required string ClonePath { get; init; }

    /// <summary>The review worktree, <c>&lt;clone&gt;/.claude/worktrees/review-&lt;repo&gt;-&lt;n&gt;</c>, detached at <see cref="Head"/>.</summary>
    public required string Worktree { get; init; }

    /// <summary>The reviewer's session name.</summary>
    public required string Reviewer { get; init; }

    /// <summary>Its background job, the first eight of its session id.</summary>
    public string? ReviewerJob { get; init; }

    public required PrReviewState State { get; init; }

    /// <summary>The <c>pilot:</c> label the node last wrote on the PR (the one its clients show before GitHub is read again); null before the first write.</summary>
    public string? MarkLabel { get; init; }

    /// <summary>The head <see cref="MarkLabel"/> was written for: a push past it makes the label stale.</summary>
    public string? MarkHead { get; init; }

    /// <summary>The reviewer's verdict once given: <c>approve</c>, <c>changes</c> or <c>comment</c>.</summary>
    public string? Verdict { get; init; }

    /// <summary>What it found: a summary, and any finding on no line.</summary>
    public string? Report { get; init; }

    /// <summary>Its findings on a line, each an inline comment when its line is in the PR's diff.</summary>
    public PrFinding[] Findings { get; init => field = value ?? []; } = [];

    /// <summary>The card that carries the verdict; the worktree goes when it closes.</summary>
    public string? Card { get; init; }

    /// <summary>
    /// The kinds of card (design question, fix capped, fix offer, fix failed) this review has raised, open or closed since: a
    /// review raises each once, so a dismissal is never undone from the same review and head (pilot #527).
    /// </summary>
    public string[] Raised { get; init => field = value ?? []; } = [];

    /// <summary>The review as GitHub will take it, written out when the verdict came in and again just before it is posted.</summary>
    public string? Draft { get; init; }

    /// <summary>When the post went to GitHub; set before the call, so a post that never came back is not made again.</summary>
    public DateTimeOffset? PostingAt { get; init; }

    /// <summary>When the node posts the review itself after GitHub's rate limit stopped its PR read (the limit's reset); null when no post waits for one.</summary>
    public DateTimeOffset? PostRetryAt { get; init; }

    /// <summary>The review GitHub made of it, by its id: posted, and never again.</summary>
    public long? PostedId { get; init; }

    /// <summary>The posted review's state as GitHub gives it: <c>APPROVED</c>, <c>CHANGES_REQUESTED</c>, <c>COMMENTED</c>.</summary>
    public string? PostedState { get; init; }

    /// <summary>The posted review's page.</summary>
    public string? PostedUrl { get; init; }

    /// <summary>When the node put the PR in its base's merge queue after an approve or comment verdict (#279); a review is decided once.</summary>
    public DateTimeOffset? QueuedAt { get; init; }

    /// <summary>
    /// Why the node did not queue it: a changes-free PR that moved, failed, closed, or has no queue, or whose design answer's fixer ended without
    /// a push, is final for this review. A note that goes with <see cref="WaitingFor"/> (a conflict, a refusal GitHub will drop by itself) is not:
    /// the node looks again. An open design question holds the queue with no note (it is looked at again).
    /// </summary>
    public string? QueueNote { get; init; }

    /// <summary>What a passed PR waits for before it can be queued (a push that takes its base in, a required check to report); null while it waits for nothing. Optional on the wire.</summary>
    public string? WaitingFor { get; init; }

    /// <summary>When the wait began; kept while it goes on at the same head, so the node rings once after a long one. Null with <see cref="WaitingFor"/>. Optional on the wire.</summary>
    public DateTimeOffset? WaitingSince { get; init; }

    /// <summary>The head at which the node tried to take the base into a passed hand PR's branch (merge it, or start the conflict fixer); tried once per head, so a restart does not try again (pilot #1776). Null while none was tried. Optional on the wire.</summary>
    public string? ConflictTriedHead { get; init; }

    /// <summary>
    /// The head at which the node started the fixer for the points a passing review left (pilot #2021): it starts one by itself once per head, so a fixer that
    /// ended without a push is not followed by another. A start that did not go sets nothing, and a person's press starts one whatever it reads.
    /// Null while none was started. Optional on the wire.
    /// </summary>
    public string? PointsFixerHead { get; init; }

    /// <summary>
    /// True while the fixer on the row is a session the node had ended with its round and a message resumed (pilot #2022): no round and no push is counted
    /// for it, and one that leaves nothing ends quietly. Null otherwise; optional on the wire.
    /// </summary>
    public bool? FixerAdopted { get; init; }

    /// <summary>
    /// Whether a fix round has run since the last verdict (pilot #2297): true once a fixer starts, false once a verdict is in. Null on a row that has had
    /// no verdict and no fixer since this was kept. Optional on the wire.
    /// </summary>
    public bool? FixRanSince { get; init; }

    /// <summary>True while the fixer on the row is the conflict fixer (merge the base, resolve the conflict): it spends no fix round and counts no push (pilot #1776). Null otherwise; optional on the wire.</summary>
    public bool? FixingConflict { get; init; }

    /// <summary>
    /// True while a fixer saved for a reboot (#916) is due to start again: kept on the row, so the node that comes up after the reboot starts it once the
    /// request is done. <see cref="FixRound"/> still counts the round it was on, which the start goes on with. Null otherwise; optional on the wire.
    /// </summary>
    public bool? FixerDue { get; init; }

    /// <summary>True when the fixer that is due (<see cref="FixerDue"/>) is the conflict fixer. Null otherwise; optional on the wire.</summary>
    public bool? FixerDueConflict { get; init; }

    /// <summary>
    /// The head the fixer is on when that is past the reviewed one: the push a fixer saved for a reboot (#916) was started again on, which is no sign that
    /// the new fixer finished, or the fixer's own push from before it said it ends on purpose (pilot #2100). Null otherwise; optional on the wire.
    /// </summary>
    public string? FixResumedHead { get; init; }

    /// <summary>The session fixing what a changes verdict found (#290), <c>&lt;machine&gt;-fix-&lt;repo&gt;-&lt;n&gt;</c>; null while none was started.</summary>
    public string? Fixer { get; init; }

    /// <summary>The fixer's background job, the first eight of its session id.</summary>
    public string? FixerJob { get; init; }

    /// <summary>The fixer job the node already resumed once with "commit and push, or say what stops you" after it ended with the head unmoved (pilot #1309); null while none was. Cleared with the other fix fields. Optional on the wire.</summary>
    public string? FixerResumedJob { get; init; }

    /// <summary>The fixer job whose PR comment the node already read for code names its push lacks (pilot #1926): a fixer is resumed over them once, and the mark is on the row so a node restart does not resume it again. Cleared with the other fix fields. Optional on the wire.</summary>
    public string? FixerClaimsLookedJob { get; init; }

    /// <summary>The keys (<c>comment:&lt;id&gt;</c>, <c>resolved:&lt;thread id&gt;</c>) of the thread replies and resolutions the current fixer was told, by its brief or by a relay while it works, so none is said twice across sweeps and restarts (pilot #1970). Null while none was. Cleared with the other fix fields. Optional on the wire.</summary>
    public string[]? FixThreadsSaid { get; init; }

    /// <summary>The fixer's worktree, <c>&lt;clone&gt;/.claude/worktrees/fix-&lt;repo&gt;-&lt;n&gt;</c>, on the PR's own branch.</summary>
    public string? FixWorktree { get; init; }

    /// <summary>True when the fixer works in a worktree that was already there (the PR's branch was checked out in it); the node never removes it. Null otherwise; optional on the wire.</summary>
    public bool? FixWorktreeBorrowed { get; init; }

    /// <summary>
    /// The folder an ended fixer left work in that the node keeps (never removes), set when the fix fields are cleared while it holds commits or files
    /// the PR does not have. It is what Push fix and a Fix it that continues in it read for a borrowed folder, which the derived fix-slug-number path
    /// does not name (pilot #1439). Null otherwise; optional on the wire.
    /// </summary>
    public string? FixLeftWorktree { get; init; }

    /// <summary>
    /// Why the folder of the fixer's work holds work its fixer said was superseded and the node could not clear (no patch saved, or the folder not
    /// removed). While it is set the node pushes nothing from that folder by any path. Carried and dropped with <see cref="FixLeftWorktree"/>. Null
    /// otherwise; optional on the wire (pilot #2100).
    /// </summary>
    public string? FixLeftSuperseded { get; init; }

    /// <summary>The id of the pr-fixer-work-held card that said the hold <see cref="FixHeldKey"/> names; carried by a fresh review's row, cleared where the hold clears. Null otherwise; optional on the wire (pilot #1513).</summary>
    public string? FixHeldCard { get; init; }

    /// <summary>What the hold was: the folder, the PR's head and the work found there. The same key found again reopens <see cref="FixHeldCard"/> instead of raising a second card. Null with it.</summary>
    public string? FixHeldKey { get; init; }

    /// <summary>
    /// The patch an earlier fixer's leftover work was saved as (under the node's fix-patches folder), carried to the PR's next fixer, whose brief names it
    /// and then clears it; also cleared when the PR merges or closes. Null otherwise; optional on the wire (pilot #1513).
    /// </summary>
    public string? FixCarriedPatch { get; init; }

    /// <summary>The commit <see cref="FixCarriedPatch"/> was made on (the head its fixer worked on); null with it.</summary>
    public string? FixCarriedPatchBase { get; init; }

    /// <summary>
    /// What a fixer said when it ended its round on purpose (<see cref="Verbs.EndFix"/>). While it names <see cref="FixResumedHead"/>, or
    /// <see cref="Head"/> with none, the node starts no fixer by itself at that head; a person's own press clears it. Null otherwise; optional on the wire (pilot #2100).
    /// </summary>
    public FixerStatedEnd? FixStatedEnd { get; init; }

    /// <summary>
    /// The last stated end that was acted on, kept for the next fixer's brief: <see cref="FixStatedEnd"/> goes when a person presses or the head
    /// moves. Null otherwise; optional on the wire (pilot #2100).
    /// </summary>
    public FixerStatedEnd? FixEndedBefore { get; init; }

    /// <summary>
    /// The last stated end that said its work is superseded, with the patch it was saved as. Never cleared: the clone's local branch may still hold
    /// those commits, so a later fixer does not work on that branch while it is ahead of origin's. Null otherwise; optional on the wire (pilot #2100).
    /// </summary>
    public FixerStatedEnd? FixSuperseded { get; init; }

    /// <summary>
    /// The author's claim on the head they are fixing themselves (<see cref="Verbs.ClaimPr"/>): while it names <see cref="Head"/> and its time is not
    /// past, the node starts no fixer by itself at that head. Stated, never worked out from worktrees. Null otherwise; optional on the wire (pilot #2100).
    /// </summary>
    public FixClaim? FixClaim { get; init; }

    /// <summary>True when the fixer's worktree is detached at the branch head, the branch being checked out in another worktree. Null otherwise; optional on the wire.</summary>
    public bool? FixDetached { get; init; }

    /// <summary>What the fixer's kept worktree held that the PR did not have when this fixer resumed in it (an earlier fixer's commits and files, as a line); null for a fresh worktree. Cleared with the other fix fields; optional on the wire.</summary>
    public string? FixResumedWork { get; init; }

    /// <summary>Which round of fixing the fixer is on, 1 for the first; null while there is no fixer.</summary>
    public int? FixRound { get; init; }

    /// <summary>The fix rounds whose fixer's work reached the PR (pilot #1734); FixRound counts fixers started, so a fixer that ended without a push is in that and not in this. Null on a row stored before it, whose pushes are unknown.</summary>
    public int? FixPushes { get; init; }

    /// <summary>
    /// Whether the fixer's push that this row's review reads changed none of the files the previous round's blocking findings name (pilot #1936), as the node read
    /// it from the push. Set on the row of that review, put on its round (<see cref="ReviewRound.FixUntouched"/>) by the verdict, and cleared there. Null when unknown;
    /// optional on the wire.
    /// </summary>
    public bool? FixUntouched { get; init; }

    /// <summary>The head <see cref="FixUntouched"/> was read for; a review starting at another head (someone else moved it) takes no answer. Null with it; optional on the wire.</summary>
    public string? FixUntouchedHead { get; init; }

    /// <summary>
    /// The most fix rounds the PR may have while its fix loop is held by the rule of #1371 (pilot #1107, #1936), raised by 'Allow one more fix round':
    /// exactly one more than the rounds it had when allowed, so the loop is held again if it still does not converge. Null until allowed; optional on the wire.
    /// </summary>
    public int? FixRoundsAllowed { get; init; }

    /// <summary>
    /// The answer to the review's design questions (findings starting <c>design:</c>) the fixer was started on: the words given on
    /// <c>review fix</c> or the author's or controller's comment after the review. Null when there was none; optional on the wire.
    /// </summary>
    public string? DesignAnswer { get; init; }

    /// <summary>
    /// Where the second read of a design question stands (pilot #1855): 1 means this review left a design question open on a PR no flight
    /// owns, so one fresh reviewer is due to try to settle it before the owner is rung; 2 means this row is that second read. Null otherwise.
    /// A second read is not a fix round: <see cref="FixRound"/> and <see cref="FixRoundsAllowed"/> are not touched. Optional on the wire.
    /// </summary>
    public int? DesignReads { get; init; }

    /// <summary>
    /// When the first review that left a design question open was posted (pilot #1855): a comment on the PR from then on answers the question, while
    /// its second read is due or running and when that read's verdict comes. Carried onto the second read's row. Null otherwise, and on a row stored
    /// before this member (the answer is then read from the row's own post). Optional on the wire.
    /// </summary>
    public DateTimeOffset? DesignAskedAt { get; init; }

    /// <summary>
    /// Every earlier round of this PR's review (pilot #1107), oldest first, kept across the fresh review a fixer's push starts: what each
    /// reviewer said, at which head, and its answers to the points before it. Null on a PR's first review and on a row stored before this member.
    /// </summary>
    public ReviewRound[]? Rounds { get; init; }

    /// <summary>The follow-up issue an earlier version of the node filed for the points left (pilot #1107); nothing sets it now (points are made by a fixer or put on the PR as a comment), it is only carried over from a stored row, so null on every new PR.</summary>
    public int? FollowUpIssue { get; init; }

    /// <summary>The keys of the points already acted on (a fixer started on them, or they went on the PR as a comment), so a later round acts only on new ones; null while none was.</summary>
    public string[]? FollowUpPoints { get; init; }

    /// <summary>The numbers of the closed issues the person chose to keep this PR open for (PIL1341), so the node flags it again only for an issue not in it; null while none was kept.</summary>
    public int[]? KeptClosedIssues { get; init; }

    /// <summary>The keys of the points the node put on the PR as a comment (a fixer deferred them as larger than the PR, or the PR's fix loop was held), so each is said there once; null while none was.</summary>
    public string[]? PointsOnPr { get; init; }

    /// <summary>Where each deferred point went (pilot #1226), one line per point as <c>reason|repo|issue|key</c>; null while none was routed.</summary>
    public string[]? DeferredFilings { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>When its worktree went: the review is over.</summary>
    public DateTimeOffset? ClosedAt { get; init; }

    /// <summary>
    /// The worktree the session named <paramref name="session"/> works in (pilot #1933): the fix worktree of the open review whose fixer it is, or the review
    /// worktree of the open one whose reviewer it is, the newest review first. Null for any other session, and for a review that is closed. The CLI and the
    /// node both read it, so a PR session's jobs run where its change is, never in the repo's main checkout.
    /// </summary>
    public static PrReviewRow? OfSession(IEnumerable<PrReviewRow> reviews, string session) =>
        reviews.Where(r => r.State != PrReviewState.Closed && r.ClosedAt is null
                && (string.Equals(r.Fixer, session, StringComparison.Ordinal) && r.FixWorktree is { Length: > 0 }
                    || string.Equals(r.Reviewer, session, StringComparison.Ordinal) && r.Worktree.Length > 0))
            .OrderByDescending(r => r.StartedAt)
            .FirstOrDefault();

    /// <summary>The folder <see cref="OfSession"/> says <paramref name="session"/> works in, or null for a session of no open PR review.</summary>
    public static string? WorktreeOfSession(IEnumerable<PrReviewRow> reviews, string session) =>
        OfSession(reviews, session) is { } review
            ? string.Equals(review.Fixer, session, StringComparison.Ordinal) ? review.FixWorktree : review.Worktree
            : null;
}

/// <summary>
/// A finding on a line of the PR's head: <c>path:line</c>, then what is wrong. <see cref="Inline"/> when the line is in the
/// PR's diff, as GitHub takes an inline comment nowhere else; one that is not goes in the review's body.
/// </summary>
public sealed record PrFinding
{
    /// <summary>The file, from the repo's root, with forward slashes.</summary>
    public required string Path { get; init; }

    /// <summary>The line in the head's file, from 1.</summary>
    public required int Line { get; init; }

    public required string Body { get; init; }

    public bool Inline { get; init; }

    public override string ToString() => $"{Path}:{Line} {Body}";

    /// <summary>
    /// <paramref name="text"/> as a finding, <c>path:line what is wrong</c> (a colon after the line is taken too), or null
    /// when it is not one.
    /// </summary>
    public static PrFinding? Parse(string? text)
    {
        var value = (text ?? "").Trim();
        var space = value.IndexOfAny([' ', '\t', '\n', '\r']);
        if (space < 0)
        {
            return null;
        }
        var at = value[..space].TrimEnd(':');
        var body = value[space..].Trim();
        var colon = at.LastIndexOf(':');
        if (colon <= 0 || body.Length == 0
            || !int.TryParse(at.AsSpan(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var line) || line < 1)
        {
            return null;
        }
        var path = at[..colon].Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal))
        {
            path = path[2..];
        }
        // A path from the repo's root, inside it: GitHub names files no other way.
        return path.Length == 0 || path.StartsWith('/') || path.Contains(':') || path.Split('/').Any(part => part is "" or "." or "..")
            ? null
            : new PrFinding { Path = path, Line = line, Body = body };
    }
}

/// <summary>Where a PR review is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<PrReviewState>))]
public enum PrReviewState
{
    [JsonStringEnumMemberName("reviewing")]
    Reviewing,

    /// <summary>Its verdict is in, on a card for the controller.</summary>
    [JsonStringEnumMemberName("reviewed")]
    Reviewed,

    /// <summary>Its card closed and its worktree went.</summary>
    [JsonStringEnumMemberName("closed")]
    Closed,
}

/// <summary>A PR review was started.</summary>
public sealed record PrReviewAddedEvent : NodeEvent
{
    public required PrReviewRow Review { get; init; }
}

/// <summary>A PR review moved on: started afresh, its verdict in, closed. The whole row, as it is now.</summary>
public sealed record PrReviewChangedEvent : NodeEvent
{
    public required PrReviewRow Review { get; init; }
}

/// <summary>
/// Closed reviews the node took out of its live state (#2280): many at once, as with jobs and cards. Each was written to the node's disk before this event, where
/// it is found again by its PR. A review whose PR is opened again comes back with a <see cref="PrReviewAddedEvent"/>.
/// </summary>
public sealed record PrReviewsRemovedEvent : NodeEvent
{
    /// <summary>The PR target (<c>pr/owner/name#n</c>) of each review to remove.</summary>
    public required string[] Targets { get; init; }
}

/// <summary>
/// A PR as a person names it: <c>owner/repo#n</c>, or its page's URL (<c>https://github.com/owner/repo/pull/n</c>, any
/// tab of it). Its target is <c>pr/owner/repo#n</c>.
/// </summary>
public sealed record PrRef(string Owner, string Name, int Number)
{
    /// <summary>The repo, <c>owner/name</c>.</summary>
    public string Repo => $"{Owner}/{Name}";

    public override string ToString() => $"{Repo}#{Number}";

    /// <summary>The PR made from its parts: <paramref name="repo"/> is <c>owner/name</c>, as a stored row keeps it, so there is nothing to parse and no null.</summary>
    public static PrRef Of(string repo, int number) =>
        repo.IndexOf('/') is > 0 and var slash
            ? new PrRef(repo[..slash], repo[(slash + 1)..], number)
            : throw new ArgumentException($"the repo '{repo}' is not owner/name", nameof(repo));

    /// <summary><paramref name="text"/> as a PR, or null when it names none.</summary>
    public static PrRef? Parse(string? text)
    {
        var value = (text ?? "").Trim();
        if (value.StartsWith(Verbs.PrTargetPrefix, StringComparison.Ordinal))
        {
            value = value[Verbs.PrTargetPrefix.Length..];
        }
        string owner, name, number;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
        {
            if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
                || uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries) is not [var o, var n, "pull", var p, ..])
            {
                return null;
            }
            (owner, name, number) = (o, n, p);
        }
        else
        {
            var hash = value.IndexOf('#');
            if (hash < 0 || value[..hash].Split('/') is not [var o, var n])
            {
                return null;
            }
            (owner, name, number) = (o, n, value[(hash + 1)..]);
        }
        return owner.Length > 0 && name.Length > 0 && Valid(owner) && Valid(name)
               && int.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pr) && pr > 0
            ? new PrRef(owner, name, pr)
            : null;

        // GitHub's names: letters, digits, dots, dashes and underscores; nothing a path or a command line would read otherwise.
        static bool Valid(string part) => part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && part is not ("." or "..");
    }
}

/// <summary>A fixer's stated end (<see cref="Verbs.EndFix"/>): who said it (the fixer's job), at which head, why, and when.</summary>
public sealed record FixerStatedEnd
{
    public string? Job { get; init; }
    public string? Head { get; init; }
    public string? Reason { get; init; }
    public bool? Superseded { get; init; }

    /// <summary>The fixer said the review's points need no change (<see cref="Verbs.NoChangeFlag"/>), so they count as acted on.</summary>
    public bool? NoChange { get; init; }
    public DateTimeOffset? At { get; init; }

    /// <summary>The patch superseded work was saved as, when there was work and it could be saved.</summary>
    public string? Patch { get; init; }
}

/// <summary>An author's claim on a PR head (<see cref="Verbs.ClaimPr"/>): which head, who, why, when, and until when it holds.</summary>
public sealed record FixClaim
{
    public string? Head { get; init; }
    public string? By { get; init; }
    public string? Why { get; init; }
    public DateTimeOffset? At { get; init; }
    public DateTimeOffset? Until { get; init; }

    /// <summary>The claim kept a conflict fixer off this head, so its end lets one be tried there.</summary>
    public bool? RefusedConflict { get; init; }
}
