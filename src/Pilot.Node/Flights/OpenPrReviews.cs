using Microsoft.Extensions.Hosting;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The review of every open PR head in a repo whose <c>pilot-review</c> property is <see cref="RepoReviewMode.OpenPrs"/> (pilot #270). Built like
/// <see cref="PrRecheck"/>: it listens to <see cref="PullRequestWatch.Looked"/> and asks GitHub nothing for a PR it skips. On each look, a PR whose
/// head has no review gets one, started as <c>review pr</c> starts it, by the node: a new PR, and a push to one already reviewed (the older head's
/// review ends and its cards close as superseded, <see cref="PrReviews"/>). It acts only on a repo whose read stamp is this node's own (<see cref="Machine"/>):
/// a repo taken from a peer's read is that peer's to look at.
/// <para>
/// Skipped at no GitHub call, in this order: a flight's PR; a PR labelled <see cref="PilotMarks.SkipReview"/>; a fork; a draft, unless this node's own
/// changes verdict made it one; a head that already has a <c>pilot/review</c> status; a head this node holds a review row of or already tried; a PR whose
/// fixer of this node is live (the fixer's push is reviewed by the fixer path). Only a PR left after those reads its repo's mode, once per look; a repo
/// set to flights or off, or whose mode could not be read, starts nothing. A granted peer that holds a flight on, or a review of, the PR keeps it.
/// </para>
/// <para>
/// A start the node makes by itself waits on the start gate's limits as a leg's start does; held, it is tried again at the next look. A head is tried
/// once: a refused start raises one card for that head, not one per look.
/// </para>
/// </summary>
public sealed class OpenPrReviews : IHostedService
{
    private readonly NodeState state;
    private readonly PrReviews reviews;
    private readonly RepoReviewModeCache modes;
    private readonly CancellationTokenSource _stopping = new();

    public OpenPrReviews(NodeState state, IGitHub github, PrReviews reviews, TimeProvider time, PullRequestWatch? watch = null)
    {
        this.state = state;
        this.reviews = reviews;
        modes = new RepoReviewModeCache(github, time);
        if (watch is not null)
        {
            watch.Looked += Looked;
        }
    }

    /// <summary>The Handled line a start leaves, naming the PR, the head and why.</summary>
    public const string StartedKind = "open-pr-review-started";

    /// <summary>The For-you card said when the review of an open PR's head could not start; once per head.</summary>
    public const string FailedKind = "open-pr-review-failed";

    /// <summary>The Handled line said once per window when the start gate holds the review of an open PR.</summary>
    public const string WaitsKind = "open-pr-review-waits";

    /// <summary>Where this says what it would have said on stderr: the node's log, nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The nodes this one reaches; null, or none held, leaves the PR to this node.</summary>
    public IFleet? Fleet { get; set; }

    /// <summary>This machine's code: a repo's read stamp is this node's own when it was put by this.</summary>
    public string Machine { get; set; } = "";

    private readonly Lock _gate = new();
    private (string[] Read, PullRequestRow[] Prs)? _pending;
    private Task? _running;
    private readonly HashSet<string> _tried = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One read of the watch: <paramref name="readRepos"/> are the repos it answered for and <paramref name="prs"/> their open PRs. Looks run one at a time,
    /// a look arriving while one runs replacing any waiting one (the newest read is the truth). Costs no GitHub call of its own for a skipped PR.
    /// </summary>
    public void Looked(string[] readRepos, PullRequestRow[] prs)
    {
        lock (_gate)
        {
            _pending = (readRepos, prs);
            _running ??= Task.Run(DrainAsync, CancellationToken.None);
        }
    }

    /// <summary>Waits until no look runs, the one that arrived while another ran included.</summary>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task? running;
            lock (_gate)
            {
                running = _running;
            }
            if (running is null)
            {
                return;
            }
            await running;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Stops the node's looks: the one running is cut off at its next GitHub or start call.</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            (string[] Read, PullRequestRow[] Prs) look;
            lock (_gate)
            {
                if (_pending is not { } next)
                {
                    _running = null;
                    return;
                }
                look = next;
                _pending = null;
            }
            try
            {
                await LookAsync(look.Read, look.Prs, _stopping.Token);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                lock (_gate)
                {
                    _pending = null;
                    _running = null;
                }
                return;
            }
            catch (Exception ex)
            {
                await Error.WriteLineAsync($"open pr reviews: a look failed: {ex.Message}");
            }
        }
    }

    private bool OwnRead(string repo) =>
        state.PullRequests()?.RepoReads.Any(s => string.Equals(s.Repo, repo, StringComparison.OrdinalIgnoreCase) && string.Equals(s.By, Machine, StringComparison.OrdinalIgnoreCase)) == true;

    private static string Short(string repo, int number) => $"{repo[(repo.IndexOf('/') + 1)..]}#{number}";

    private static string TriedKey(string repo, int number, string head) => $"{repo}#{number}@{head}";

    /// <summary>The reason a PR is not reviewed by the node on its own, from the row and the node's own state alone; null when nothing here rules it out.</summary>
    private string? SkipWhy(PullRequestRow row)
    {
        var pr = new PrRef(row.Repo.Split('/')[0], row.Repo.Split('/')[1], row.Number);
        var held = reviews.Of(pr);
        if (row.Flight is not null || row.Head?.StartsWith("flight/", StringComparison.Ordinal) == true
            || reviews.FlightOwner(pr, row.Head ?? "", row.Fork ?? false) is not null)
        {
            return "a flight's PR";
        }
        if (row.Labels.Contains(PilotMarks.SkipReview, StringComparer.OrdinalIgnoreCase))
        {
            return "labelled skip-review";
        }
        if (row.Fork == true)
        {
            return "from a fork";
        }
        if (row.Draft && held is not { Verdict: "changes" })
        {
            return "a draft";
        }
        if (row.HeadSha is not { Length: > 0 } head)
        {
            return "its head is not known";
        }
        if (row.Review is not null)
        {
            return "its head has a review";
        }
        if (state.PrReviews().Any(r => string.Equals(r.Repo, row.Repo, StringComparison.OrdinalIgnoreCase) && r.Number == row.Number && string.Equals(r.Head, head, StringComparison.OrdinalIgnoreCase)))
        {
            return "this node holds a review of its head";
        }
        lock (_gate)
        {
            if (_tried.Contains(TriedKey(row.Repo, row.Number, head)))
            {
                return "its head was tried";
            }
        }
        if (held is { Fixer: not null })
        {
            return "its fixer is live";
        }
        return null;
    }

    private async Task LookAsync(string[] readRepos, PullRequestRow[] prs, CancellationToken cancellationToken)
    {
        var read = new HashSet<string>(readRepos, StringComparer.OrdinalIgnoreCase);
        var mode = new Dictionary<string, RepoReviewMode>(StringComparer.OrdinalIgnoreCase);
        var looked = 0;
        var started = 0;
        foreach (var row in prs.Where(p => read.Contains(p.Repo) && OwnRead(p.Repo)))
        {
            looked++;
            if (SkipWhy(row) is not null)
            {
                continue;
            }
            if (!mode.TryGetValue(row.Repo, out var repoMode))
            {
                mode[row.Repo] = repoMode = await modes.ModeAsync(row.Repo, cancellationToken);
            }
            if (repoMode != RepoReviewMode.OpenPrs)
            {
                continue;
            }
            if (await StartAsync(row, cancellationToken))
            {
                started++;
            }
        }
        await Error.WriteLineAsync($"open pr reviews: looked at {looked} PRs of {read.Count} repos, {started} reviews started");
    }

    /// <summary>Starts the review of <paramref name="row"/>'s head; true when it did (or queued it on admission).</summary>
    private async Task<bool> StartAsync(PullRequestRow row, CancellationToken cancellationToken)
    {
        var head = row.HeadSha ?? "";
        var target = Verbs.PrTarget(row.Repo, row.Number);
        var pr = new PrRef(row.Repo.Split('/')[0], row.Repo.Split('/')[1], row.Number);
        var silent = new List<string>();
        if (await PeerHolds.HolderAsync(Fleet, row.Repo, row.Number, silent, Error, "open pr reviews", cancellationToken) is { } peer)
        {
            await Error.WriteLineAsync($"open pr reviews: {Short(row.Repo, row.Number)} is {peer}'s, left to it");
            return false;
        }

        // The start gate, as a leg's start meets it: held, the review waits and the next look asks again.
        var models = reviews.Models;
        var key = $"{Verbs.ReviewPr} {target}";
        if (reviews.Gate.HoldBecause(key, models.StartLimitFor(row.Repo), models.WeekLimit, WaitsKind, target, $"The review of {Short(row.Repo, row.Number)} waits to start",
            models.WeekPaceFor(row.Repo), models.Model(RoleModels.Reviewer)) is not null)
        {
            return false;
        }

        var why = reviews.Of(pr) is { } earlier && !string.Equals(earlier.Head, head, StringComparison.OrdinalIgnoreCase)
            ? $"a push after a review at {CommitRefs.Short(earlier.Head)}"
            : "a new PR";
        lock (_gate)
        {
            // Once per head, whatever comes of the start.
            _tried.Add(TriedKey(row.Repo, row.Number, head));
        }
        var result = await reviews.RunAsync(new CommandRequest { Verb = Verbs.ReviewPr, Target = target, Who = "node" }, cancellationToken).ToEndAsync(cancellationToken);
        if (!result.Ok)
        {
            state.CloseCardsAbout(target, "tried again", FailedKind);
            state.RaiseCard(CardBin.ForYou, FailedKind, target, $"The review of {Short(row.Repo, row.Number)} at {CommitRefs.Short(head)} could not start",
                $"{result.Error ?? "the review did not start"} ({why}). The node tries each head once: a push to the PR, or `pilot review pr {row.Repo}#{row.Number}`, starts it again.", link: row.Url);
            return false;
        }
        reviews.Gate.Taken(key);
        state.CloseCardsAbout(target, "its review started", FailedKind);
        var running = reviews.Of(pr) is { } now && string.Equals(now.Head, head, StringComparison.OrdinalIgnoreCase);
        state.RaiseCard(CardBin.Handled, StartedKind, target,
            $"Review of {Short(row.Repo, row.Number)} at {CommitRefs.Short(head)} {(running ? "started" : "queued")}: {why}", link: row.Url);
        return true;
    }
}
