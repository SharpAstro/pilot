using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>A merged PR as <c>gh pr list --state merged</c> names it: its number, its head branch and the commit that branch was at when it merged (PIL1101).</summary>
public sealed record MergedPullRequest(int Number, string HeadRef, string HeadOid);

/// <summary>What one read of a PR says about the issues it closes (PIL1341).</summary>
/// <param name="Issues">The numbers of the issues of its own repo it closes when it merges (GitHub's closingIssuesReferences).</param>
/// <param name="State">The PR's state from the same read: OPEN, CLOSED or MERGED.</param>
/// <param name="Foreign">An issue of another repo it closes, as <c>owner/name#n</c>, which is not checked here; null when none.</param>
public sealed record PrClosingIssues(int[] Issues, string State, string? Foreign = null)
{
    public bool Open => string.Equals(State, "OPEN", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A flight's PR on GitHub: its number, state and head.</summary>
/// <param name="Mergeable">GitHub's word on whether it merges into its base: MERGEABLE, CONFLICTING, or UNKNOWN while it works it out.</param>
/// <param name="Rebaseable">GraphQL's <c>canBeRebased</c>: whether its commits replay onto the base. Read only for a MERGEABLE PR whose base merges by rebase (null otherwise: not asked, so no call is made on a squash repo).</param>
/// <param name="Title">Its title, as read by repo and number; empty otherwise.</param>
/// <param name="Author">Its author's login, as read by repo and number; empty otherwise.</param>
/// <param name="Base">The branch it goes into, as read by repo and number; empty otherwise.</param>
/// <param name="Labels">The labels it carries, as read by branch; null when the read did not ask for them.</param>
/// <param name="MergeCommit">The commit it merged as on its base, as read by branch; empty before it merges or when not read.</param>
/// <param name="MergedAt">When it merged, as read by branch; null before it merges or when not read.</param>
public sealed record PullRequest(int Number, string State, string Head, string Url, string Mergeable = "", string Title = "", string Author = "", string Base = "", IReadOnlyList<string>? Labels = null, string MergeCommit = "", DateTimeOffset? MergedAt = null, bool Draft = false, string HeadRef = "", bool Fork = false, bool? Rebaseable = null);

/// <summary>
/// A GitHub Actions run on a commit: <paramref name="Status"/> is <c>queued</c>, <c>in_progress</c> or <c>completed</c>, and
/// <paramref name="Conclusion"/> (<c>success</c>, <c>failure</c>, <c>cancelled</c>…) is null until it has completed.
/// </summary>
/// <param name="Event">What started it (<c>push</c>, <c>pull_request</c>…).</param>
/// <param name="CompletedAt">When it completed; null while it runs.</param>
public sealed record WorkflowRun(long Id, string Name, string Status, string? Conclusion, string Url, string Event, DateTimeOffset? CompletedAt);

/// <summary>A merge-group workflow run not completed (#867): its id, the queue branch it runs on, its status and when it was made.</summary>
public sealed record MergeGroupRun(long Id, string Branch, string Status, DateTimeOffset CreatedAt)
{
    /// <summary>The branch every merge group of GitHub's merge queue is made on, <c>gh-readonly-queue/&lt;base&gt;/pr-&lt;n&gt;-&lt;sha&gt;</c>.</summary>
    public const string BranchPrefix = "gh-readonly-queue/";

    /// <summary>The runs of one <c>id, branch, status, created_at</c> line each (tab-separated, as gh's <c>@tsv</c> prints them); a line that does not read is left out.</summary>
    public static MergeGroupRun[] Parse(string output) =>
        [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => line.Split('\t')).Where(f => f.Length == 4)
            .Select(f => long.TryParse(f[0], System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0
                && DateTimeOffset.TryParse(f[3], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var created)
                ? new MergeGroupRun(id, f[1], f[2], created) : null)
            .OfType<MergeGroupRun>()];
}

/// <summary>
/// A GitHub Actions run on a PR's branch with the runner time it used (PIL795): <paramref name="RunnerMinutes"/> is the sum of its
/// jobs' durations over every attempt, a job still running counted up to the time asked.
/// </summary>
/// <param name="Name">Its workflow's name.</param>
/// <param name="Status"><c>queued</c>, <c>in_progress</c> or <c>completed</c>.</param>
/// <param name="Conclusion">Null until it has completed.</param>
/// <param name="StartedAt">When it started (its first attempt).</param>
/// <param name="CompletedAt">When it last completed; null while it runs.</param>
/// <param name="Attempt">Its <c>run_attempt</c>: 1, and one more for each time it was run again (pilot #1283 keys a run's log by it).</param>
/// <param name="FailedJobs">
/// The names of its jobs that failed in their latest attempt, read from the same jobs answer as its runner minutes; null when that answer
/// could not be read. Pilot #1283 counts a run as an outside review that never reached a model only when every one of them is.
/// </param>
/// <param name="WorkflowPath">The workflow file that made the run (<c>.github/workflows/ci.yml</c>), from the <c>path</c> of the Actions answer; null when the answer has none.</param>
public sealed record CiRun(long Id, string Name, string Status, string? Conclusion, string Event, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, double RunnerMinutes, int Attempt = 1,
    IReadOnlyList<string>? FailedJobs = null, string? WorkflowPath = null);

/// <summary>
/// Where a PR stands in its base's merge queue. <paramref name="State"/> and <paramref name="Head"/> are the PR's own
/// (<c>OPEN</c>, <c>MERGED</c>, <c>CLOSED</c>); <paramref name="Queued"/> whether it is in the queue now, at
/// <paramref name="Position"/>; <paramref name="RemovedAt"/> and <paramref name="RemovedReason"/> its last removal from the
/// queue, when that came after its last joining it. A merge through the queue is a removal too, with the reason <c>merged</c>.
/// </summary>
/// <param name="JoinedAt">When the PR last joined the queue (its last <c>AddedToMergeQueueEvent</c>); null when the timeline does not say (#867).</param>
public sealed record MergeQueueState(string State, string Head, bool Queued, int? Position = null, DateTimeOffset? RemovedAt = null, string? RemovedReason = null, DateTimeOffset? JoinedAt = null);

/// <summary>
/// A failed check of a PR: its name (its job's name), its page, the workflow run behind it (null for a check that is no workflow run) and the
/// job its page names (<c>/job/&lt;id&gt;</c>, one attempt's job: a rerun makes a new one).
/// </summary>
public sealed record FailedCheck(string Name, string? Link, long? RunId, long? JobId = null);

/// <summary>A workflow run's state now: its <c>run_attempt</c>, whether its status is completed, and its <c>updated_at</c> (the attempt's end once completed).</summary>
public sealed record RunState(int Attempt, bool Completed, DateTimeOffset UpdatedAt)
{
    /// <summary>Reads gh's <c>[.run_attempt, .status, .updated_at] | @tsv</c> line; null when it is not three fields of the right shape.</summary>
    public static RunState? Parse(string output)
    {
        var fields = output.Trim().Split('\t');
        return fields.Length == 3
            && int.TryParse(fields[0], System.Globalization.CultureInfo.InvariantCulture, out var attempt) && attempt > 0
            && DateTimeOffset.TryParse(fields[2], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var updated)
            ? new RunState(attempt, fields[1] == "completed", updated)
            : null;
    }
}

/// <summary>
/// Where a PR's checks stand: <paramref name="Status"/> a <see cref="ChoiceStatus"/> (failing, pending, passing),
/// <paramref name="Done"/> of <paramref name="Total"/> checks finished (a skipped one is finished), and the first that failed by
/// <paramref name="FailedName"/> and <paramref name="FailedLink"/>, the page of its run.
/// </summary>
/// <remarks>
/// <paramref name="CiStatus"/> is where the checks stand with the node's own <see cref="PilotMarks.StatusContext"/> status left out
/// (pilot #1897): that status is the node's word on a review, not a CI check, so a head whose only red context is it is not red CI.
/// Null in a summary built without it, which then reads as <see cref="Status"/>; see <see cref="Ci"/>. <see cref="FailedName"/> and
/// <see cref="FailedLink"/> name the first failed CI check, and the pilot/review status only when nothing else failed.
/// </remarks>
public sealed record ChecksSummary(string Status, int Done, int Total, string? FailedName = null, string? FailedLink = null, string? CiStatus = null)
{
    /// <summary>Where the CI checks stand, the pilot/review status not counted: <see cref="CiStatus"/>, or <see cref="Status"/> when none was worked out.</summary>
    public string Ci => CiStatus ?? Status;

    /// <summary>The node's own word for checks GitHub did not answer; never a <see cref="ChoiceStatus"/>, never on the wire or a card.</summary>
    public const string UnreadStatus = "unread";

    /// <summary>Checks GitHub gave no answer for: not "no checks" (null), not passing, failing or pending.</summary>
    public static ChecksSummary Unread { get; } = new(UnreadStatus, 0, 0);

    /// <summary>True for <see cref="Unread"/>.</summary>
    public bool IsUnread => Status == UnreadStatus;
}

/// <summary>
/// A failed GitHub Actions run, read for what it said: its id and page, the jobs that failed, and the log of those jobs
/// (<c>gh run view --log-failed</c>, its tail when long), which <see cref="FailureSignature"/> reads the failed tests from.
/// </summary>
/// <param name="Id">The run.</param>
/// <param name="Url">Its page.</param>
/// <param name="FailedJobs">The jobs that failed.</param>
/// <param name="Log">The failed jobs' log.</param>
/// <param name="Workflow">The workflow it belongs to, to find the base's run of the same one; null when not read.</param>
public sealed record FailedRun(long Id, string Url, string[] FailedJobs, string Log, string? Workflow = null)
{
    /// <summary>The jobs GitHub force-cancelled while a step still ran (they kept no log); empty when none (in memory only, not a stored record).</summary>
    public IReadOnlyList<ForceCancelledJob> ForceCancelled { get; init; } = [];
}

/// <summary>
/// A job cancelled while one of its steps was still running (its step and job timeouts did not act, GitHub kept no log): conclusion
/// cancelled with a step whose status is not completed. A job cancelled by a newer push has every step completed and is none.
/// </summary>
/// <param name="Name">The job's name.</param>
/// <param name="Step">The step left running (the first step not completed).</param>
/// <param name="Started">When the job started; null when not read.</param>
/// <param name="Cancelled">When it was cancelled; null when not read.</param>
public sealed record ForceCancelledJob(string Name, string Step, DateTimeOffset? Started, DateTimeOffset? Cancelled);

/// <summary>
/// The base branch's latest completed push run of a workflow: whether it passed, and when it did not the log of its failed jobs
/// (<see cref="FailureSignature"/> reads the failed tests from it). The evidence that a failure seen in a PR is not the PR's own.
/// </summary>
/// <param name="Id">The run.</param>
/// <param name="Passed">True when it concluded success.</param>
/// <param name="Log">The failed jobs' log; empty when it passed.</param>
public sealed record BaseRun(long Id, bool Passed, string Log);

/// <summary>The one word for where a PR's merge stands on GitHub, as <see cref="MergeState.Kind"/>.</summary>
public static class MergeKinds
{
    /// <summary>Checks still run: the Merge button arms the merge.</summary>
    public const string Pending = "pending";

    /// <summary>Nothing stands in its way: the Merge button merges, or joins the queue.</summary>
    public const string Ready = "ready";

    /// <summary>GitHub's auto-merge is armed on it.</summary>
    public const string Armed = "armed";

    /// <summary>In the base's merge queue.</summary>
    public const string Queued = "queued";

    /// <summary>It conflicts with its base.</summary>
    public const string Conflicts = "conflicts";

    /// <summary>Behind its base, which a rule says it must not be to merge.</summary>
    public const string Behind = "behind";

    /// <summary>A failed check, a review still to come or a draft keeps it from merging; <see cref="MergeState.Reason"/> says which.</summary>
    public const string Blocked = "blocked";

    /// <summary>A review asks for changes.</summary>
    public const string ChangesRequested = "changes-requested";

    /// <summary>
    /// Mergeable, but not rebaseable, on a base that merges by rebase: "Conflict (rebase only): known, lands squashed". A merge of main
    /// that resolved a conflict cannot be replayed by rebase; the node lays the PR as one commit at landing. Handled, never trouble.
    /// </summary>
    public const string RebaseOnly = "rebase-only";

    public const string Merged = "merged";

    public const string Closed = "closed";
}

/// <summary>
/// Where a PR's merge stands, as GitHub has it (<c>gh pr view</c>'s mergeStateStatus, mergeable, checks, auto-merge request and
/// review decision, and the merge queue's entry), never as pilot guesses it: one <see cref="Kind"/> (<see cref="MergeKinds"/>)
/// the card's Merge button mirrors.
/// </summary>
/// <param name="Done">Checks finished (a skipped one is finished), of <paramref name="Total"/>.</param>
/// <param name="Position">Its place in the merge queue when <see cref="MergeKinds.Queued"/>, when GitHub says.</param>
/// <param name="Reason">What blocks it, in words, when <see cref="MergeKinds.Blocked"/>; what an <see cref="MergeKinds.Armed"/> merge waits for once its checks are green (<c>a review</c>), when it does.</param>
/// <param name="FailedName">The first failed check, and <paramref name="FailedLink"/> its page.</param>
/// <param name="DroppedFromQueue">Why GitHub took it out of the queue unmerged, when it did and it is not queued again.</param>
/// <param name="Draft">The PR is a draft: the <see cref="MergeKinds.Blocked"/> that is cleared by marking it ready for review, not by an approval.</param>
/// <param name="AwaitsCheck">A <see cref="MergeKinds.Pending"/> with every check shown green: GitHub says BLOCKED because a required check has yet to be created (a gate job starts only once the builds finish), the gap between the last build and it.</param>
public sealed record MergeState(string Kind, int Done = 0, int Total = 0, int? Position = null, string? Reason = null, string? FailedName = null, string? FailedLink = null, string? DroppedFromQueue = null, bool AwaitsCheck = false, bool Draft = false)
{
    /// <summary>The checks' progress as the card says it: <c>6 of 7</c>; null with no checks.</summary>
    public string? Progress => Total > 0 ? ArmedProgress.Say(Done, Total) : null;

    /// <summary>Nothing stands in its way: <see cref="MergeKinds.Ready"/>, or <see cref="MergeKinds.RebaseOnly"/>, which lands all the same.</summary>
    public bool IsReady => Kind is MergeKinds.Ready or MergeKinds.RebaseOnly;

    /// <summary>The queue place as the card says it: <c>position 2</c>; null when GitHub did not say.</summary>
    public string? Place => Position is { } position ? $"position {position}" : null;
}

/// <summary>
/// What GitHub says of a PR that bears on its merge, as <see cref="GhCli.ReadMergeState"/> reads it: <paramref name="State"/>
/// (<c>OPEN</c>, <c>MERGED</c>, <c>CLOSED</c>), the draft flag, <c>mergeStateStatus</c>, <c>mergeable</c> and <c>reviewDecision</c>, whether
/// auto-merge is armed, and its checks as (bucket, name, link), the bucket as <see cref="GhCli.CheckBucket"/> says.
/// </summary>
/// <param name="Rebaseable">GraphQL's <c>canBeRebased</c>, null when not read.</param>
/// <param name="BaseRebases">The PR's base merges by rebase (<see cref="MergeMethods.Rebases"/>): only then does a false <paramref name="Rebaseable"/> mean anything.</param>
internal sealed record MergeFacts(string? State, bool Draft, string? MergeStateStatus, string? Mergeable, string? ReviewDecision, bool AutoMerge,
    IReadOnlyList<(string Bucket, string? Name, string? Link)> Checks, bool? Rebaseable = null, bool BaseRebases = false);

/// <summary>What GitHub's Priority field says of an issue: whether the repo has the field (and the token reads it), and the level, null when unset.</summary>
public sealed record PriorityRead(bool HasField, IssuePriority? Level)
{
    /// <summary>The repo or org has no Priority field, or the token cannot read it: the <c>pilot: priority</c> label stands in.</summary>
    public static PriorityRead NoField { get; } = new(false, null);
}

/// <summary>The GitHub calls a merge needs, so a test decides what GitHub says.</summary>
public interface IGitHub
{
    /// <summary>The Priority field of issue <paramref name="number"/>: <see cref="PriorityRead.NoField"/> where the repo has none or gh cannot read it, a null level where it is unset.</summary>
    Task<PriorityRead> IssuePriorityAsync(string repoPath, int number, CancellationToken cancellationToken);

    /// <summary>
    /// Makes the org's Priority issue field (single select: Urgent, High, Medium, Low) when it has none; an existing one is never renamed or
    /// added to. True when it was made, false when it was there.
    /// </summary>
    /// <exception cref="FlightException">The owner is no organization, or GitHub or the token refused it.</exception>
    Task<bool> EnsurePriorityFieldAsync(string repoPath, CancellationToken cancellationToken);

    /// <summary>The names of the labels the repo has; empty when gh cannot say.</summary>
    Task<string[]> RepoLabelsAsync(string repoPath, CancellationToken cancellationToken);

    /// <summary>Deletes <paramref name="label"/> from the repo (gone already counts as deleted).</summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task DeleteRepoLabelAsync(string repoPath, string label, CancellationToken cancellationToken);

    /// <summary>How many open issues carry <paramref name="label"/>.</summary>
    /// <exception cref="FlightException">gh could not say.</exception>
    Task<int> OpenIssuesWithLabelAsync(string repoPath, string label, CancellationToken cancellationToken);

    /// <summary>Sets the Priority field of issue <paramref name="number"/> to <paramref name="level"/>; null clears it.</summary>
    /// <exception cref="FlightException">The repo has no such field or GitHub refused it.</exception>
    Task SetIssuePriorityAsync(string repoPath, int number, IssuePriority? level, CancellationToken cancellationToken);

    /// <summary>
    /// Where PR <paramref name="number"/>'s merge stands on GitHub (<see cref="MergeState"/>); null when GitHub would not say
    /// (<c>UNKNOWN</c> while it works the PR out, or no answer).
    /// </summary>
    Task<MergeState?> MergeStateAsync(string repoPath, int number, CancellationToken cancellationToken);

    /// <summary>
    /// The newest open PRs of the repo at <paramref name="repoPath"/>, each with everything the single reads answer for it, from one
    /// GraphQL call (pilot #1293: one read per repo per look, not three per PR). Null when GitHub would not say, and by default:
    /// the caller then reads each PR on its own.
    /// </summary>
    Task<OpenPullRequest[]?> OpenPullRequestsByHeadAsync(string repoPath, CancellationToken cancellationToken) => Task.FromResult<OpenPullRequest[]?>(null);

    /// <summary>The PR whose head is <paramref name="branch"/> in the repo at <paramref name="repoPath"/>, or null without one.</summary>
    Task<PullRequest?> PullRequestAsync(string repoPath, string branch, CancellationToken cancellationToken);

    /// <summary>
    /// Merges PR <paramref name="number"/> by <paramref name="method"/>, refused by GitHub unless its head is still
    /// <paramref name="head"/>. Where its base has a merge queue it joins the queue instead, by the queue's own method, and
    /// lands once the queue's checks pass: the PR's MERGED, as ever, says it landed. True when it was queued, not merged.
    /// </summary>
    Task<bool> MergeAsync(string repoPath, int number, string head, string method, CancellationToken cancellationToken);

    /// <summary>
    /// Marks PR <paramref name="number"/> a draft (<paramref name="draft"/>), which GitHub will not merge, or ready for review
    /// again. Asking for the state it is in already is no error.
    /// </summary>
    /// <exception cref="FlightException">gh could not change it.</exception>
    Task SetDraftAsync(string repoPath, int number, bool draft, CancellationToken cancellationToken);

    /// <summary>Opens a PR from <paramref name="branch"/> (pushed already) into <paramref name="baseBranch"/>; returns it.</summary>
    Task<PullRequest> CreateAsync(string repoPath, string branch, string baseBranch, string title, string body, CancellationToken cancellationToken);

    /// <summary>
    /// Opens a draft PR from <paramref name="branch"/> (pushed already) into <paramref name="baseBranch"/>, so the checks a
    /// <c>pull_request</c> starts run on it (a merge batch's branch, whose push alone starts no CI); returns its number.
    /// </summary>
    /// <exception cref="FlightException">gh could not open it.</exception>
    Task<int> OpenDraftAsync(string repoPath, string branch, string baseBranch, string title, string body, CancellationToken cancellationToken);

    /// <summary>Closes PR <paramref name="number"/> unmerged, with <paramref name="comment"/>; one closed or merged already is left as it is.</summary>
    /// <exception cref="FlightException">gh could not close it.</exception>
    Task ClosePullRequestAsync(string repoPath, int number, string comment, CancellationToken cancellationToken);

    /// <summary>The issues PR <paramref name="number"/> closes when it merges (GitHub's closingIssuesReferences) and its state, from one read; null when GitHub would not say (PIL1341).</summary>
    Task<PrClosingIssues?> ClosingIssuesAsync(string repoPath, int number, CancellationToken cancellationToken) => Task.FromResult<PrClosingIssues?>(null);

    /// <summary>Whether issue <paramref name="number"/> is closed (true), open (false), or null when GitHub would not say (#753).</summary>
    Task<bool?> IssueClosedAsync(string repoPath, int number, CancellationToken cancellationToken) => Task.FromResult<bool?>(null);

    /// <summary>Whether issue <paramref name="number"/> is closed, how and by which PRs, from one read; null when GitHub would not say (pilot #1442).</summary>
    Task<IssueClosure?> IssueClosureAsync(string repoPath, int number, CancellationToken cancellationToken) => Task.FromResult<IssueClosure?>(null);

    /// <summary>
    /// The latest merged PRs of the repo at <paramref name="repoPath"/> (<c>gh pr list --state merged</c>, up to <paramref name="limit"/>), one call
    /// for all of them, so the branch sweep reads GitHub once per repo and not once per flight (PIL1101). Null when GitHub would not say.
    /// </summary>
    Task<MergedPullRequest[]?> MergedPullRequestsAsync(string repoPath, int limit, CancellationToken cancellationToken) => Task.FromResult<MergedPullRequest[]?>(null);

    /// <summary>
    /// Where PR <paramref name="number"/>'s checks stand: <see cref="ChoiceStatus.Failing"/> when any failed,
    /// <see cref="ChoiceStatus.Pending"/> while any runs, <see cref="ChoiceStatus.Passing"/> when all passed (skipped ones
    /// aside), null with no checks or when GitHub would not say.
    /// </summary>
    Task<string?> ChecksAsync(string repoPath, int number, CancellationToken cancellationToken);

    /// <summary>
    /// The workflow runs GitHub Actions made for <paramref name="commit"/> in the repo at <paramref name="repoPath"/>, newest
    /// first; none when it made none (yet). A run the commit's push started is the one that publishes its packages.
    /// </summary>
    /// <exception cref="FlightException">gh could not list them.</exception>
    Task<WorkflowRun[]> WorkflowRunsAsync(string repoPath, string commit, CancellationToken cancellationToken);

    /// <summary>
    /// Every workflow run GitHub Actions made for <paramref name="branch"/> (the PR's head branch) in the repo at
    /// <paramref name="repoPath"/>, newest first, each with the runner time its jobs used, so a flight's CI can be counted (PIL795).
    /// A run that has completed is read once and kept; one still running is read again at each call.
    /// </summary>
    /// <exception cref="FlightException">gh could not list them.</exception>
    Task<CiRun[]> CiRunsAsync(string repoPath, string branch, CancellationToken cancellationToken);

    /// <summary>
    /// The repos of <paramref name="owner"/> (an organization or a user), most recently pushed first, with their default branches: what the CI
    /// capacity count looks at (PIL987). Null when GitHub would not say, and by default.
    /// </summary>
    Task<CiRepo[]?> OwnerReposAsync(string owner, CancellationToken cancellationToken) => Task.FromResult<CiRepo[]?>(null);

    /// <summary>The newest workflow runs of <paramref name="repo"/> (<c>owner/name</c>), any status, in one call; null when GitHub would not say, and by default.</summary>
    Task<CiCountRun[]?> RepoRunsAsync(string repo, CancellationToken cancellationToken) => Task.FromResult<CiCountRun[]?>(null);

    /// <summary>The jobs of run <paramref name="run"/> of <paramref name="repo"/> (<c>owner/name</c>) as GitHub lists them now; null when GitHub would not say, and by default.</summary>
    Task<CiCountJob[]?> CiRunJobsAsync(string repo, long run, CancellationToken cancellationToken) => Task.FromResult<CiCountJob[]?>(null);

    /// <summary>
    /// PR <paramref name="number"/>'s checks as <see cref="ChecksAsync"/> reads them, with how many are done of how many, and the
    /// first failed one; null with no checks or when GitHub would not say.
    /// </summary>
    Task<ChecksSummary?> ChecksSummaryAsync(string repoPath, int number, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the repo at <paramref name="repoPath"/> allows GitHub's auto-merge (<c>allow_auto_merge</c>), which GitHub then
    /// waits on and does itself, node up or not. False when it is off or GitHub would not say. Kept for a while per repo.
    /// </summary>
    Task<bool> AutoMergeAllowedAsync(string repoPath, CancellationToken cancellationToken);

    /// <summary>
    /// The same setting as <see cref="AutoMergeAllowedAsync"/>, three ways: true (on), false (off, so no PR there can be armed) or
    /// null (a failed call, or a token that cannot see it). Same REST call and cache: an answer is kept 10 minutes, and a failed or null read is
    /// no answer, only remembered as unknown for a minute so a repo the token cannot read is not asked on every guard.
    /// </summary>
    Task<bool?> AutoMergeSettingAsync(string repoPath, CancellationToken cancellationToken);

    /// <summary>
    /// The merge methods the repo at <paramref name="repoPath"/> allows (<c>allow_squash_merge</c>, <c>allow_rebase_merge</c>,
    /// <c>allow_merge_commit</c>); null when GitHub would not say. Kept for a while per repo.
    /// </summary>
    Task<AllowedMergeMethods?> AllowedMergeMethodsAsync(string repoPath, CancellationToken cancellationToken);

    /// <summary>
    /// Whether <paramref name="branch"/> of the repo at <paramref name="repoPath"/> is open to a plain push: no branch protection
    /// (<c>branches/{branch}</c>'s <c>protected</c>) and no ruleset rule applying to it (<c>rules/branches/{branch}</c> empty).
    /// False when either is set or GitHub would not say: an unreadable answer counts as protected.
    /// </summary>
    Task<bool> BranchUnprotectedAsync(string repoPath, string branch, CancellationToken cancellationToken);

    /// <summary>
    /// The method (<c>REBASE</c>, <c>SQUASH</c> or <c>MERGE</c>) of the merge queue of <paramref name="branch"/> in the repo at
    /// <paramref name="repoPath"/>: the <c>merge_queue</c> rule's <c>parameters.merge_method</c> of <c>rules/branches/{branch}</c>.
    /// Null when no such rule applies or GitHub would not say.
    /// </summary>
    Task<string?> MergeQueueMethodAsync(string repoPath, string branch, CancellationToken cancellationToken);

    /// <summary>
    /// The check timeout of the merge queue of <paramref name="branch"/>, in minutes: the <c>merge_queue</c> rule's
    /// <c>parameters.check_response_timeout_minutes</c> of <c>rules/branches/{branch}</c>, read at most once an hour per repo and branch (#867).
    /// Null when no such rule applies or GitHub would not say.
    /// </summary>
    Task<int?> QueueCheckTimeoutAsync(string repoPath, string branch, CancellationToken cancellationToken) => Task.FromResult<int?>(null);

    /// <summary>
    /// Whether <paramref name="branch"/> merges its PRs by rebase (<see cref="MergeMethods.Rebases"/> over the merge queue's method and
    /// the repo's allowed methods). Kept for a while per repo and branch, so asking it on every look costs no call.
    /// </summary>
    Task<bool> BaseMergesByRebaseAsync(string repoPath, string branch, CancellationToken cancellationToken);

    /// <summary>
    /// Arms GitHub's auto-merge on PR <paramref name="number"/>: it merges by <paramref name="method"/> once its required checks
    /// pass, refused unless its head is still <paramref name="head"/>. Never merges: a PR GitHub would merge now (CLEAN, HAS_HOOKS,
    /// UNSTABLE: its running checks are not required) is refused, and the caller waits for it itself.
    /// </summary>
    /// <exception cref="FlightException">GitHub would not arm it (a PR with nothing to wait for, a repo without auto-merge).</exception>
    Task ArmAutoMergeAsync(string repoPath, int number, string head, string method, CancellationToken cancellationToken);

    /// <summary>Disarms GitHub's auto-merge on PR <paramref name="number"/> (<c>gh pr merge --disable-auto</c>); no error when it was not armed.</summary>
    /// <exception cref="FlightException">gh could not turn it off.</exception>
    Task DisarmAutoMergeAsync(string repoPath, int number, CancellationToken cancellationToken);

    /// <summary>
    /// Whether GitHub's auto-merge is armed on PR <paramref name="number"/> (its <c>autoMergeRequest</c>), whatever state the PR
    /// shows otherwise; null when GitHub would not say. Armed, it merges whatever head the PR has once its checks pass.
    /// </summary>
    Task<bool?> AutoMergeArmedAsync(string repoPath, int number, CancellationToken cancellationToken);

    /// <summary>
    /// Takes PR <paramref name="number"/> out of its base's merge queue (GraphQL <c>dequeuePullRequest</c>); no error when it is not
    /// queued, or its base has no queue.
    /// </summary>
    /// <exception cref="FlightException">GitHub would not take it out.</exception>
    Task DequeueAsync(string repoPath, int number, CancellationToken cancellationToken);

    /// <summary>Runs PR <paramref name="number"/>'s failed workflow runs again (<c>gh run rerun --failed</c>); how many runs it asked for.</summary>
    /// <exception cref="FlightException">The PR has no failed run, or gh could not rerun one.</exception>
    Task<int> RerunFailedChecksAsync(string repoPath, int number, CancellationToken cancellationToken);

    /// <summary>
    /// The failed workflow run behind PR <paramref name="number"/>: its own checks' (the first failed run whose log can be read), or with
    /// <paramref name="mergeGroup"/> the merge queue's run for it (the <c>merge_group</c> run whose branch is the PR's queue entry).
    /// Read before a failed run is run again, which replaces the failed jobs' logs. Null when there is none or GitHub would not say: a
    /// read that fails is no failure to look at, and never an exception that stops a look.
    /// </summary>
    Task<FailedRun?> FailedRunAsync(string repoPath, int number, bool mergeGroup, CancellationToken cancellationToken) => Task.FromResult<FailedRun?>(null);

    /// <summary>
    /// The latest completed push run of <paramref name="workflow"/> (any workflow when null) on <paramref name="baseBranch"/>, with its failed
    /// log when it failed. Null when none could be read: unknown, never "passed".
    /// </summary>
    Task<BaseRun?> BaseRunAsync(string repoPath, string baseBranch, string? workflow, CancellationToken cancellationToken) => Task.FromResult<BaseRun?>(null);

    /// <summary>Every failed check of PR <paramref name="number"/> with its page and run; empty when there is none or GitHub would not say.</summary>
    Task<FailedCheck[]> FailedChecksAsync(string repoPath, int number, CancellationToken cancellationToken) => Task.FromResult<FailedCheck[]>([]);

    /// <summary>
    /// What <c>gh run view --log-failed</c> prints for run <paramref name="runId"/>: the empty string when it printed nothing; null when gh
    /// could not say, which is no answer and asked again.
    /// </summary>
    Task<string?> RunFailedLogAsync(string repoPath, long runId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>
    /// Workflow run <paramref name="runId"/>'s state now, from one REST call: its attempt, whether it is completed and its <c>updated_at</c>.
    /// Null when gh could not say. A no-model review run's rerun schedule is read from it, never held in memory.
    /// </summary>
    Task<RunState?> RunStateAsync(string repoPath, long runId, CancellationToken cancellationToken) => Task.FromResult<RunState?>(null);

    /// <summary>The repo's merge-group workflow runs not completed (queued, waiting or in progress), newest first; null when gh could not say (#867).</summary>
    Task<MergeGroupRun[]?> OpenQueueRunsAsync(string repoPath, CancellationToken cancellationToken) => Task.FromResult<MergeGroupRun[]?>(null);

    /// <summary>The repo's merge-queue branches now (<see cref="MergeGroupRun.BranchPrefix"/>…, without <c>refs/heads/</c>); null when gh could not say.</summary>
    Task<string[]?> QueueBranchesAsync(string repoPath, CancellationToken cancellationToken) => Task.FromResult<string[]?>(null);

    /// <summary>Cancels workflow run <paramref name="runId"/>; a <see cref="FlightException"/> with GitHub's words when it refuses.</summary>
    Task CancelRunAsync(string repoPath, long runId, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Starts workflow file <paramref name="workflow"/> (<c>dotnet.yml</c>) on <paramref name="branch"/> by its <c>workflow_dispatch</c> trigger (PIL987); the run
    /// is then listed by <see cref="WorkflowRunsAsync"/> for the branch's head. The default refuses: a client that cannot dispatch says so.
    /// </summary>
    /// <exception cref="FlightException">GitHub refused it (no such trigger on the branch's workflow, no permission).</exception>
    Task DispatchWorkflowAsync(string repoPath, string workflow, string branch, CancellationToken cancellationToken) =>
        throw new FlightException("this GitHub client cannot dispatch a workflow");

    /// <summary>Whether the repo at <paramref name="repoPath"/> is public (hosted runners on a public repo cost nothing); false when it is private or GitHub would not say.</summary>
    Task<bool> RepoPublicAsync(string repoPath, CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>
    /// Runs the failed jobs of workflow run <paramref name="runId"/> again (<c>gh run rerun --failed</c>). The default does nothing, as a gh
    /// that cannot; a failure is a <see cref="FlightException"/>.
    /// </summary>
    Task RerunRunAsync(string repoPath, long runId, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Where PR <paramref name="number"/> stands in its base's merge queue; null when its base has none, or GitHub would not say.</summary>
    Task<MergeQueueState?> MergeQueueAsync(string repoPath, int number, CancellationToken cancellationToken);

    /// <summary>
    /// As <see cref="MergeQueueAsync"/>, but GitHub's rate limit is a <see cref="RateLimitedException"/> rather than null, so a caller that reads null as
    /// "no merge queue" is never told so by a refused read (#1464). The default is the plain read, as a gh with no limit.
    /// </summary>
    Task<MergeQueueState?> MergeQueueOrLimitAsync(string repoPath, int number, CancellationToken cancellationToken) => MergeQueueAsync(repoPath, number, cancellationToken);

    /// <summary>The repo's open issues, most recently updated first.</summary>
    /// <exception cref="FlightException">gh could not list them.</exception>
    Task<IssueInfo[]> IssuesAsync(string repoPath, CancellationToken cancellationToken);

    /// <summary>The repo's open PRs with their draft state and checks, in one call, newest first.</summary>
    /// <exception cref="FlightException">gh could not list them.</exception>
    Task<PullRequestStatus[]> OpenPullRequestsAsync(string repoPath, CancellationToken cancellationToken);

    /// <summary>The paths PR <paramref name="number"/> changes, all of them (not the first page): what a planner's overlap check compares its own files with.</summary>
    /// <exception cref="FlightException">gh could not list them.</exception>
    Task<string[]> PullRequestFilesAsync(string repoPath, int number, CancellationToken cancellationToken);

    /// <summary>
    /// The open PRs of <paramref name="repos"/> (<c>owner/name</c>), from one paged GraphQL search for all of them, each with its
    /// merge state read (<see cref="PullRequestSearch"/>), and what the read cost; the flights are not known to it. The repos must
    /// make a query within GitHub's limit (<see cref="PullRequestSearch.Batches"/>). The same call also reads the PRs merged or closed since
    /// <paramref name="closedSince"/> (the caller's clock, so a test's fake time rules it), in an aliased second search paged by its own cursor.
    /// </summary>
    /// <exception cref="RateLimitedException">GitHub's rate limit stopped it.</exception>
    /// <exception cref="FlightException">gh could not search.</exception>
    Task<PullRequestSearch.Read> OpenPullRequestsInAsync(string[] repos, DateTimeOffset closedSince, CancellationToken cancellationToken);

    /// <summary>Opens an issue in the repo at <paramref name="repoPath"/>; returns it as listed.</summary>
    /// <exception cref="FlightException">gh could not create it.</exception>
    Task<IssueInfo> CreateIssueAsync(string repoPath, string title, string? body, CancellationToken cancellationToken);

    /// <summary>
    /// Opens an issue as <see cref="CreateIssueAsync"/> does and gives it <paramref name="labels"/> (pilot #1226), each made in the repo when it has none like it.
    /// The issue exists once it is made: a label refused after that throws with the issue made (the caller never files it twice).
    /// </summary>
    /// <exception cref="FlightException">gh could not create it or label it.</exception>
    async Task<IssueInfo> CreateIssueWithLabelsAsync(string repoPath, string title, string? body, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        var made = await CreateIssueAsync(repoPath, title, body, cancellationToken);
        foreach (var label in labels)
        {
            await AddIssueLabelAsync(repoPath, made.Number, label, cancellationToken);
        }
        return made with { Labels = [.. labels] };
    }

    /// <summary>Replaces the body of issue <paramref name="number"/> (pilot #1226: the issue of a flight names that flight once it is made).</summary>
    /// <exception cref="FlightException">gh could not save it.</exception>
    Task EditIssueBodyAsync(string repoPath, int number, string body, CancellationToken cancellationToken);

    /// <summary>
    /// Closes issue <paramref name="number"/> as completed with <paramref name="comment"/>; one closed already is left as it is.
    /// </summary>
    /// <exception cref="FlightException">gh could not close it.</exception>
    Task CloseIssueAsync(string repoPath, int number, string comment, CancellationToken cancellationToken);

    /// <summary>Reopens closed issue <paramref name="number"/> with <paramref name="comment"/>; one open already only gets the comment. Nothing by default.</summary>
    /// <exception cref="FlightException">gh could not reopen it.</exception>
    Task ReopenIssueAsync(string repoPath, int number, string comment, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Whether the clone at <paramref name="repoPath"/> is on this machine, so gh can run in it; its folder existing by default.</summary>
    bool IsCloned(string repoPath) => Directory.Exists(repoPath);

    /// <summary>The body of PR <paramref name="number"/>; null when it cannot be read (and by default).</summary>
    /// <exception cref="FlightException">gh could not read it.</exception>
    Task<string?> PullRequestBodyAsync(string repoPath, int number, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>Saves the body of PR <paramref name="number"/>. Nothing by default.</summary>
    /// <exception cref="FlightException">gh could not save it.</exception>
    Task EditPullRequestBodyAsync(string repoPath, int number, string body, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Issue <paramref name="number"/>'s title, or null when it has none.</summary>
    /// <exception cref="FlightException">gh could not read it (pilot #1401), said with gh's exit and words.</exception>
    Task<string?> IssueTitleAsync(string repoPath, int number, CancellationToken cancellationToken);

    /// <summary>PR <paramref name="number"/> of <paramref name="repo"/> (<c>owner/name</c>), with its title, author and base: any repo, cloned here or not.</summary>
    /// <exception cref="FlightException">gh could not read it.</exception>
    Task<PullRequest> PullRequestOfAsync(string repo, int number, CancellationToken cancellationToken);

    /// <summary>Clones <paramref name="repo"/> (<c>owner/name</c>) into <paramref name="path"/>, under gh's sign-in, so a private repo clones too.</summary>
    /// <exception cref="FlightException">gh could not clone it.</exception>
    Task CloneAsync(string repo, string path, CancellationToken cancellationToken);

    /// <summary>The login gh is signed in as: the controller, in whose name a review goes on GitHub. Null when gh cannot say.</summary>
    Task<string?> LoginAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Posts the review in <paramref name="payload"/> (a file, its full path) to PR <paramref name="number"/> of
    /// <paramref name="repo"/>, as one call; returns the review GitHub made.
    /// </summary>
    /// <exception cref="FlightException">gh said GitHub refused it, so nothing was posted. Anything else may have been.</exception>
    Task<PostedReview> PostReviewAsync(string repo, int number, string payload, CancellationToken cancellationToken);

    /// <summary>
    /// The reviews on PR <paramref name="number"/> of <paramref name="repo"/>, as GitHub lists them; null when this GitHub cannot say.
    /// What the node looks at to learn whether a post a restart cut off reached the PR.
    /// </summary>
    /// <exception cref="FlightException">gh could not read them (a rate limit is a <see cref="RateLimitedException"/>).</exception>
    Task<IReadOnlyList<ReviewOnPr>?> ReviewsOfAsync(string repo, int number, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ReviewOnPr>?>(null);

    /// <summary>
    /// The custom repository properties of <paramref name="repo"/> (<c>owner/name</c>) as name to value (<c>properties/values</c>); null when this GitHub
    /// cannot say (a 404, a repo outside an org, a refusal). What <see cref="RepoReviewModes"/> reads the repo's review mode from.
    /// </summary>
    /// <exception cref="FlightException">A rate limit is a <see cref="RateLimitedException"/>.</exception>
    Task<IReadOnlyDictionary<string, string>?> RepoPropertiesAsync(string repo, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyDictionary<string, string>?>(null);

    /// <summary>
    /// Sets the <see cref="PilotMarks.StatusContext"/> commit status on <paramref name="sha"/> of the repo at
    /// <paramref name="repoPath"/> to <paramref name="state"/> (<c>pending</c>, <c>success</c>, <c>failure</c>), linking to
    /// <paramref name="targetUrl"/>. A status belongs to its commit, so a later head has none until it is set there.
    /// </summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task SetCommitStatusAsync(string repoPath, string sha, string state, string description, string? targetUrl, CancellationToken cancellationToken);

    /// <summary>
    /// Makes <paramref name="label"/> the one <c>pilot:</c> label of PR <paramref name="number"/>: created in the repo when
    /// it has none like it, added, and every other <c>pilot:</c> label taken off.
    /// </summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task SetPilotLabelAsync(string repoPath, int number, string label, CancellationToken cancellationToken);

    /// <summary>Takes <paramref name="label"/> off PR <paramref name="number"/>; no error when it has none like it.</summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task RemoveLabelAsync(string repoPath, int number, string label, CancellationToken cancellationToken);

    /// <summary>The labels issue <paramref name="number"/> carries; empty when gh cannot say.</summary>
    Task<string[]> IssueLabelsAsync(string repoPath, int number, CancellationToken cancellationToken);

    /// <summary>
    /// The labels issue <paramref name="number"/> carries, as <see cref="IssueLabelsAsync"/> reads them, but a gh failure throws instead of
    /// reading as no labels: a caller that acts on a label's absence (the hold sweep releasing a hold) must tell a failed read from a missing label.
    /// </summary>
    /// <exception cref="FlightException">gh could not read the issue.</exception>
    Task<string[]> IssueLabelsOrThrowAsync(string repoPath, int number, CancellationToken cancellationToken) =>
        IssueLabelsAsync(repoPath, number, cancellationToken);

    /// <summary>Issue <paramref name="number"/>'s labels and, when <paramref name="wantTitle"/>, its title; the default asks the two reads, the gh one makes one call (<see cref="ItemRead"/>).</summary>
    Task<ItemRead> IssueReadAsync(string repoPath, int number, bool wantTitle, CancellationToken cancellationToken) =>
        ItemRead.OfAsync(() => IssueLabelsAsync(repoPath, number, cancellationToken), wantTitle ? () => IssueTitleAsync(repoPath, number, cancellationToken) : null);

    /// <summary>Adds <paramref name="label"/> to issue <paramref name="number"/>, creating it in the repo when it has none like it.</summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task AddIssueLabelAsync(string repoPath, int number, string label, CancellationToken cancellationToken);

    /// <summary>Makes <paramref name="label"/> in the repo when it has none like it (already there counts as made).</summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task EnsureLabelAsync(string repoPath, string label, CancellationToken cancellationToken);

    /// <summary>Takes <paramref name="label"/> off issue <paramref name="number"/>.</summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task RemoveIssueLabelAsync(string repoPath, int number, string label, CancellationToken cancellationToken);

    /// <summary>Comments on issue <paramref name="number"/> in the controller's name.</summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task CommentIssueAsync(string repoPath, int number, string body, CancellationToken cancellationToken);

    /// <summary>The comments of issue <paramref name="number"/>, oldest first; none by default.</summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task<IReadOnlyList<PrComment>> IssueCommentsAsync(string repoPath, int number, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PrComment>>([]);

    /// <summary>The conversation comments of PR <paramref name="number"/> (not its review comments), oldest first; none by default.</summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task<IReadOnlyList<PrComment>> PrCommentsAsync(string repoPath, int number, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PrComment>>([]);

    /// <summary>The review threads of PR <paramref name="number"/> with their replies and resolved state; null when GitHub would not say (the default).</summary>
    /// <exception cref="FlightException">GitHub refused it (a rate limit is a <see cref="RateLimitedException"/>).</exception>
    Task<IReadOnlyList<ReviewThread>?> ReviewThreadsAsync(string repoPath, int number, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ReviewThread>?>(null);

    /// <summary>
    /// Opens an issue in the repo and links it as a sub-issue of issue <paramref name="parent"/> (the sub-issues REST API, with the
    /// new issue's database id); returns its number and URL. An issue that could not be linked is closed again, not left behind.
    /// </summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task<SubTask> CreateSubIssueAsync(string repoPath, int parent, string title, string? body, CancellationToken cancellationToken);

    /// <summary>Closes issue <paramref name="number"/> as not planned with <paramref name="comment"/>: a sub-issue whose leg was removed.</summary>
    /// <exception cref="FlightException">gh could not close it.</exception>
    Task CloseSubIssueAsync(string repoPath, int number, string comment, CancellationToken cancellationToken);

    /// <summary>The sub-issues of issue <paramref name="parent"/>, open and closed; empty when gh cannot say.</summary>
    Task<SubTaskItem[]> SubIssuesAsync(string repoPath, int parent, CancellationToken cancellationToken);

    /// <summary>The repo's open milestones.</summary>
    /// <exception cref="FlightException">gh could not list them.</exception>
    Task<Milestone[]> MilestonesAsync(string repoPath, CancellationToken cancellationToken);

    /// <summary>Makes a milestone called <paramref name="title"/> in the repo.</summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task<Milestone> CreateMilestoneAsync(string repoPath, string title, string description, CancellationToken cancellationToken);

    /// <summary>The repo's <see cref="IdeaIds.Milestone"/> milestone, made when it has none.</summary>
    /// <exception cref="FlightException">gh could not read or make it.</exception>
    Task<Milestone> IdeasMilestoneAsync(string repoPath, CancellationToken cancellationToken);

    /// <summary>
    /// The issues of the milestone called <paramref name="milestone"/>, open and closed, newest first; none when the repo has no such
    /// milestone (reading never makes one).
    /// </summary>
    /// <exception cref="FlightException">gh could not list them.</exception>
    Task<MilestoneIssue[]> MilestoneIssuesAsync(string repoPath, string milestone, CancellationToken cancellationToken);

    /// <summary>Opens an issue in the milestone called <paramref name="milestone"/>; returns it as GitHub has it.</summary>
    /// <exception cref="FlightException">gh could not create it.</exception>
    Task<MilestoneIssue> CreateIssueInMilestoneAsync(string repoPath, string title, string? body, string milestone, CancellationToken cancellationToken);

    /// <summary>Issue <paramref name="number"/> as GitHub has it now; null when the repo has no such issue.</summary>
    /// <exception cref="FlightException">gh could not read it.</exception>
    Task<MilestoneIssue?> IssueNowAsync(string repoPath, int number, CancellationToken cancellationToken);

    /// <summary>
    /// Moves issue <paramref name="number"/> to the milestone called <paramref name="milestone"/>, when its <c>updated_at</c> is still
    /// <paramref name="ifUpdatedAt"/>; false (nothing written) when GitHub has moved it on since.
    /// </summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task<bool> MoveIssueAsync(string repoPath, int number, string milestone, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken);

    /// <summary>The repo's open issues, in a milestone or in none, newest first.</summary>
    /// <exception cref="FlightException">gh could not list them.</exception>
    Task<MilestoneIssue[]> OpenMilestoneIssuesAsync(string repoPath, CancellationToken cancellationToken);

    /// <summary>
    /// Puts issue <paramref name="number"/> in the milestone called <paramref name="milestone"/>, or in none when it is null, when its
    /// <c>updated_at</c> is still <paramref name="ifUpdatedAt"/>; false (nothing written) when GitHub has moved it on since.
    /// </summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task<bool> SetIssueMilestoneAsync(string repoPath, int number, string? milestone, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken);

    /// <summary>
    /// Transfers issue <paramref name="number"/> to <paramref name="toRepo"/> (<c>owner/name</c>), when its <c>updated_at</c> is still
    /// <paramref name="ifUpdatedAt"/>; returns the issue as it is there (a new number, and no milestone: a transfer drops it), or null (nothing
    /// written) when GitHub has moved it on since.
    /// </summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task<MilestoneIssue?> TransferIssueAsync(string repoPath, int number, string toRepo, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken);

    /// <summary>
    /// Closes issue <paramref name="number"/> as not planned, with <paramref name="comment"/>, when its <c>updated_at</c> is still
    /// <paramref name="ifUpdatedAt"/>; false (nothing written) when GitHub has moved it on since.
    /// </summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task<bool> CloseIssueNotPlannedAsync(string repoPath, int number, string comment, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken);

    /// <summary>
    /// Saves issue <paramref name="number"/>'s title and body, when its <c>updated_at</c> is still <paramref name="ifUpdatedAt"/>; false
    /// (nothing written) when GitHub has moved it on since. The guard reads the issue immediately before the write.
    /// </summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task<bool> EditIssueAsync(string repoPath, int number, string title, string body, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken);

    /// <summary>
    /// Commits an idea's image to <c>ideas/&lt;id&gt;.&lt;ext&gt;</c> on the repo's <see cref="IdeaImages.Branch"/> branch (made on first use,
    /// as an orphan commit); returns the URL an issue body shows it by. GitHub has no API for its own issue attachments.
    /// </summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task<string> UploadIdeaImageAsync(string repoPath, string id, string ext, byte[] bytes, CancellationToken cancellationToken);

    /// <summary>The bytes of <c>ideas/&lt;id&gt;.&lt;ext&gt;</c> on the repo's <see cref="IdeaImages.Branch"/> branch; null when it is not there.</summary>
    /// <exception cref="FlightException">gh could not read it.</exception>
    Task<byte[]?> IdeaImageAsync(string repoPath, string id, string ext, CancellationToken cancellationToken);

    /// <summary>
    /// Writes <paramref name="files"/> (path in <paramref name="folder"/>, bytes) as the whole of <paramref name="folder"/>, one commit with <paramref name="message"/>
    /// on <paramref name="branch"/>, through the git data API (pilot#1782). With <paramref name="continueBranch"/> the commit's parent is the branch's tip; without it,
    /// or when the branch is not there, the parent is the default branch's tip and the branch is made there or moved there. Everything outside the folder is the
    /// parent's, and a file the folder had and the set lacks is gone. Returns the commit and the default branch's name.
    /// </summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task<FolderCommit> CommitFolderAsync(string repoPath, string branch, bool continueBranch, string folder, string message, IReadOnlyDictionary<string, byte[]> files, CancellationToken cancellationToken);

    /// <summary>Every file of <paramref name="branch"/> (path, bytes), read at its tip; null when the repo has no such branch. A design published before pilot#1782 is on one.</summary>
    /// <exception cref="FlightException">gh could not read it.</exception>
    Task<IReadOnlyDictionary<string, byte[]>?> BranchFilesAsync(string repoPath, string branch, CancellationToken cancellationToken);

    /// <summary>Whether <paramref name="path"/> (a file or a folder) is there at <paramref name="commit"/>: true when GitHub answers for it, false when it has none (PIL1208).</summary>
    /// <exception cref="FlightException">gh could not ask.</exception>
    Task<bool> FileAtAsync(string repoPath, string commit, string path, CancellationToken cancellationToken);

    /// <summary>Deletes branch <paramref name="branch"/>; a branch that is not there is success (PIL1208).</summary>
    /// <exception cref="FlightException">GitHub refused it.</exception>
    Task DeleteBranchAsync(string repoPath, string branch, CancellationToken cancellationToken);

    /// <summary>The files under <paramref name="folder"/> at <paramref name="commit"/> (path relative to the folder, bytes); null when the commit has no such folder (PIL1208).</summary>
    /// <exception cref="FlightException">gh could not read it.</exception>
    Task<IReadOnlyDictionary<string, byte[]>?> FolderFilesAtAsync(string repoPath, string commit, string folder, CancellationToken cancellationToken);

    /// <summary>The repo's open issues that carry <paramref name="label"/>, newest first, with their bodies (PIL1171).</summary>
    /// <exception cref="FlightException">gh could not list them.</exception>
    Task<MilestoneIssue[]> LabelledIssuesAsync(string repoPath, string label, CancellationToken cancellationToken);

    /// <summary>The repo's issues that carry <paramref name="label"/> in every state, open and closed, newest first, with their bodies (#1502): a built design's issue is closed and still holds its id.</summary>
    /// <exception cref="FlightException">gh could not list them.</exception>
    Task<MilestoneIssue[]> AllLabelledIssuesAsync(string repoPath, string label, CancellationToken cancellationToken);

    /// <summary>Opens an issue carrying <paramref name="label"/> (made in the repo when it has none like it); returns it as GitHub has it.</summary>
    /// <exception cref="FlightException">gh could not create it.</exception>
    Task<MilestoneIssue> CreateLabelledIssueAsync(string repoPath, string title, string body, string label, CancellationToken cancellationToken);
}

/// <summary>What <see cref="IGitHub.CommitFolderAsync"/> made: the commit's sha, and the name of the repo's default branch, which a PR from the branch merges into.</summary>
public sealed record FolderCommit(string Sha, string DefaultBranch);

/// <summary>A review GitHub made: its id, its state (<c>APPROVED</c>, <c>CHANGES_REQUESTED</c>, <c>COMMENTED</c>) and its page.</summary>
public sealed record PostedReview(long Id, string State, string Url);

/// <summary>A review on a PR as GitHub lists it: who wrote it, its state, the commit it was made at and when it was submitted.</summary>
public sealed record ReviewOnPr(long Id, string State, string CommitId, DateTimeOffset SubmittedAt, string Login, string Url);

/// <summary>A conversation comment on a PR: who wrote it, what it says, when.</summary>
public sealed record PrComment(string Author, string Body, DateTimeOffset CreatedAt);

/// <summary>One comment of a review thread: who wrote it, what, when, and the review (database id) it belongs to, when GitHub says.</summary>
public sealed record ReviewThreadComment(long DatabaseId, string Author, string Body, DateTimeOffset CreatedAt, long? ReviewId);

/// <summary>A review thread of a PR: the line comment and the replies after it, and whether it is resolved (and by whom).</summary>
public sealed record ReviewThread(string Id, string Path, int? Line, int? OriginalLine, bool IsResolved, string? ResolvedBy, IReadOnlyList<ReviewThreadComment> Comments);

/// <summary><see cref="IGitHub"/> by the gh CLI, as v1's dashboard merged (<c>gh pr merge --match-head-commit</c>).</summary>
public sealed partial class GhCli : IGitHub
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    public async Task CloneAsync(string repo, string path, CancellationToken cancellationToken)
    {
        var parent = PathFolder.Of(Path.GetFullPath(path));
        Directory.CreateDirectory(parent);
        // A clone takes longer than gh's other calls: a big repo is minutes of fetching.
        var (exit, output, error) = await RunAsync(["repo", "clone", repo, path], parent, cancellationToken, TimeSpan.FromMinutes(20));
        if (exit != 0)
        {
            throw new FlightException($"gh could not clone {repo}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        // Later fetches are git's own, run by the node with no one to answer a credential window: the clone asks gh for
        // its credentials, as gh's own clone did, and nothing else (the empty value drops every helper set above it).
        foreach (var value in new[] { "", "!gh auth git-credential" })
        {
            await RunGitAsync(["config", "--local", "--add", "credential.https://github.com.helper", value], path, cancellationToken);
        }
    }

    public async Task<string?> LoginAsync(CancellationToken cancellationToken)
    {
        var (exit, output, _) = await RunAsync(["api", "user", "-q", ".login"], Path.GetTempPath(), cancellationToken);
        return exit == 0 && output.Trim() is { Length: > 0 } login ? login : null;
    }

    private static string Clip(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";

    private static async Task RunGitAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
    {
        var run = await new GitCli().RunAsync(args, cwd, cancellationToken);
        if (!run.Ok)
        {
            throw new FlightException($"git {string.Join(' ', args)} failed in {cwd}: {run.Why}");
        }
    }
}
