using System.Globalization;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node.Designs;

/// <summary>
/// The repo-relative design id, minted from GitHub (#1502): a design with a repo takes the next number after the highest any node has written on the repo's
/// <see cref="DesignSyncText.Label"/> issues (open and closed), so two nodes never mint the same <c>TIA-DSN3</c>. The id is claimed by the design's issue, whose meta line
/// names it (<see cref="DesignIssueDocument.ClaimBlock"/>); a claim that finds an issue with a lower number holding the same id gives way and takes the next number.
/// </summary>
public sealed partial class DesignSync
{
    /// <summary>
    /// The prefix a repo's designs and flights carry (<see cref="FlightCodes.PrefixFor"/> over this node's flights), by the repo's folder name. The node wires its own flights in;
    /// a sync built without it works the prefix out from the name alone.
    /// </summary>
    public Func<string, string>? PrefixOf { get; init; }

    /// <summary>How many times one mint claims a number before it gives up (each try after the first follows a rival claim or an issue changed meanwhile).</summary>
    public int MintTries { get; set; } = 4;

    // One mint at a time on this node: two designs made together never both read the same highest number.
    private readonly SemaphoreSlim _minting = new(1, 1);

    /// <summary>The repo <paramref name="design"/> is minted on: one made here with no repo id whose repo (its issue's, else its own) is on GitHub; null for any other (no GitHub call is made for it).</summary>
    private RepoInfo? MintRepo(DesignRow design) =>
        design is { MadeOn: null, RepoId: null } && Resolve(design.IssueRepo ?? design.Repo) is { GitHub: { Length: > 0 } } info ? info : null;

    /// <summary>Whether <paramref name="design"/> is one that would be minted on GitHub: made here, no repo id yet, its repo on GitHub.</summary>
    public bool CanMint(DesignRow design) => MintRepo(design) is not null;

    /// <summary>
    /// Gives design <paramref name="id"/> its repo-relative id when it has a repo on GitHub and none yet, and says the design as it stands. A GitHub that does not answer within
    /// <see cref="Deadline"/>, or refuses, leaves the design as it was (a later sweep mints it): this never throws for GitHub. A design with no repo, or one not on GitHub, makes no call.
    /// </summary>
    public async Task<DesignRow> TryMintAsync(string id, CancellationToken cancellationToken)
    {
        var design = store.Find(id) ?? throw new DesignException($"There is no design {id}");
        return (await MintOneAsync(design, cancellationToken).ConfigureAwait(false)).Row;
    }

    /// <summary>
    /// As <see cref="TryMintAsync"/>, and says why a design that would be minted was not (R1.5 of #1502's review): its issue is held, its repo has issues off, or GitHub
    /// failed (with what it said). Null when the design has its repo id, or would not be minted at all. A build reads it to build under the local key and say which case it was.
    /// </summary>
    public async Task<(DesignRow Row, string? WhyNot)> MintWithReasonAsync(string id, CancellationToken cancellationToken)
    {
        var design = store.Find(id) ?? throw new DesignException($"There is no design {id}");
        var (row, _, whyNot) = await MintOneAsync(design, cancellationToken).ConfigureAwait(false);
        return (row, row.RepoId is null ? whyNot : null);
    }

    /// <summary>
    /// What to tell the person who just made design <paramref name="row"/> (#1502): it is given its repo id where that can be had, and the answer says it with the local key (<c>TIA-DSN3 (DSN-3)</c>);
    /// GitHub not answering leaves <c>DSN-3</c> and says its repo id follows when GitHub answers. A design that would not be minted (no repo, or not on GitHub) is its local key, with no GitHub call.
    /// </summary>
    public async Task<string> MadeAnswerAsync(DesignRow row, CancellationToken cancellationToken)
    {
        if (!CanMint(row))
        {
            return row.Id;
        }
        var minted = await TryMintAsync(row.Id, cancellationToken).ConfigureAwait(false);
        return minted.RepoId is { } repoId ? $"{repoId} ({minted.Id})" : $"{minted.Id} (its repo id follows when GitHub answers)";
    }

    // The design as it stands, whether GitHub failed (the sweep skips the repo for the round), and why it was not minted when it was not (held, issues off, GitHub's failure).
    private async Task<(DesignRow Row, bool Failed, string? WhyNot)> MintOneAsync(DesignRow design, CancellationToken cancellationToken)
    {
        if (MintRepo(design) is not { GitHub: { } gitHub } info)
        {
            return (design, false, null);
        }
        if (IssuesOff.IsOff(gitHub))
        {
            return (design, false, $"{info.GitHub} has issues disabled, so no repo id is minted on it for now");
        }
        await _minting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Read again under the lock: a mint that ran first has given the design its id.
            design = store.Find(design.Id) ?? design;
            if (design.RepoId is not null)
            {
                return (design, false, null);
            }
            using var deadline = Deadlined(cancellationToken);
            return await MintAsync(design, info, deadline.Token).ConfigureAwait(false) is { } minted
                ? (minted, false, null)
                : (design, false, $"its issue {info.GitHub}#{design.IssueNumber?.ToString(CultureInfo.InvariantCulture)} is held ({PilotMarks.Hold}), so no node mints on it");
        }
        catch (Exception ex) when (ex is FlightException or DesignException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            string whyNot;
            if (ex is FlightException && IssuesOff.Noted(gitHub, ex.Message))
            {
                whyNot = $"{info.GitHub} has issues disabled, so no repo id is minted on it for {IssuesOff.For.TotalHours:0} h";
                await Error.WriteLineAsync($"design: {info.GitHub} has issues disabled, so its designs are not given a repo id for {IssuesOff.For.TotalHours:0} h").ConfigureAwait(false);
            }
            else
            {
                whyNot = $"GitHub failed on {info.GitHub}: {(ex is OperationCanceledException ? "it did not answer within " + Deadline : ex.Message)}";
                await Error.WriteLineAsync($"design: {design.Id} was not given a repo id on {info.GitHub}: {(ex is OperationCanceledException ? "it took longer than " + Deadline : ex.Message)}").ConfigureAwait(false);
            }
            return (store.Find(design.Id) ?? design, true, whyNot);
        }
        finally
        {
            _minting.Release();
        }
    }

    // The mint: null when the design's issue is held (no node acts on it), else the design with its id on the record.
    private async Task<DesignRow?> MintAsync(DesignRow design, RepoInfo info, CancellationToken token)
    {
        var prefix = PrefixOf?.Invoke(info.Name) ?? FlightCodes.PrefixFor(info.Name, [], []);
        if (design.IssueNumber is { } held)
        {
            var own = await github.IssueNowAsync(info.Path, held, token).ConfigureAwait(false)
                ?? throw new FlightException($"{info.GitHub} has no issue #{held.ToString(CultureInfo.InvariantCulture)}");
            if (own.Labels?.Contains(PilotMarks.Hold, StringComparer.OrdinalIgnoreCase) == true)
            {
                return null;
            }
            // A record an older release rewrote, or a crash after the claim: the issue already names this node's design, so it takes that id back and mints no other.
            // It does so only when no issue with a lower number holds that id: an interrupted claim can name an id a rival won, and then the mint loop gives it the next number.
            if (DesignIssueDocument.Meta(own.Body) is { RepoId: { } written } named && Of(written) is { } back
                && string.Equals(named.Node, node, StringComparison.OrdinalIgnoreCase) && string.Equals(named.Design, design.Id, StringComparison.Ordinal)
                && !HasRival(await github.AllLabelledIssuesAsync(info.Path, DesignSyncText.Label, token).ConfigureAwait(false), held, back, design.Id))
            {
                return store.Update(design.Id, r => r with { RepoId = back });
            }
        }
        for (var attempt = 0; attempt < MintTries; attempt++)
        {
            var listed = await github.AllLabelledIssuesAsync(info.Path, DesignSyncText.Label, token).ConfigureAwait(false);
            // The number counts across every prefix written on the repo, so two nodes that work the repo's prefix out differently (PrefixOf reads each node's own flights) still never mint one id twice.
            var repoId = DesignIdText.RepoRelative(prefix, Highest(listed) + 1);
            if (design.IssueNumber is not { } mine)
            {
                // The claim is the issue itself, made with the id in it; its number is on the record before anything else, so a retry never makes a second issue.
                var made = await github.CreateLabelledIssueAsync(info.Path, DesignIssueDocument.TitleWith(null, repoId, design.Title),
                    DesignIssueDocument.ClaimBlock(design.Id, repoId, node, design.Title), DesignSyncText.Label, token).ConfigureAwait(false);
                mine = made.Number;
                design = store.Update(design.Id, r => r with { IssueRepo = info.GitHub, IssueNumber = made.Number });
            }
            else
            {
                var now = await github.IssueNowAsync(info.Path, mine, token).ConfigureAwait(false)
                    ?? throw new FlightException($"{info.GitHub} has no issue #{mine.ToString(CultureInfo.InvariantCulture)}");
                var body = DesignIssueDocument.WithRepoId(now.Body, repoId, design.Id, node, design.Title);
                var title = DesignIssueDocument.TitleWith(now.Title, repoId, design.Title);
                // An issue changed since it was read is read again on the next try.
                if ((body != now.Body || title != now.Title) && !await github.EditIssueAsync(info.Path, mine, title, body, now.UpdatedAt, token).ConfigureAwait(false))
                {
                    continue;
                }
            }
            // The claim stands when no issue with a lower number holds the same id (and is not this design's own: one issue keeps one design).
            var after = await github.AllLabelledIssuesAsync(info.Path, DesignSyncText.Label, token).ConfigureAwait(false);
            var rival = HasRival(after, mine, repoId, design.Id);
            if (!rival)
            {
                return store.Update(design.Id, r => r with { RepoId = repoId });
            }
        }
        throw new FlightException($"{info.GitHub}: a repo id for {design.Id} was claimed {MintTries.ToString(CultureInfo.InvariantCulture)} times and each was taken first");
    }

    // Whether an issue numbered below mine names repoId for another design (this node's own design on that issue does not count: one issue keeps one design).
    private bool HasRival(IEnumerable<MilestoneIssue> issues, int mine, string repoId, string designId) =>
        issues.Any(i => i.Number < mine && DesignIssueDocument.Meta(i.Body) is { RepoId: { } other } m
            && string.Equals(other, repoId, StringComparison.OrdinalIgnoreCase)
            && !(string.Equals(m.Node, node, StringComparison.OrdinalIgnoreCase) && string.Equals(m.Design, designId, StringComparison.Ordinal)));

    /// <summary>The highest number any node has written as a repo-relative id (<c>TIA-DSN3</c>, whatever its prefix) in the meta line of <paramref name="issues"/>; 0 when none has.</summary>
    internal static int Highest(IEnumerable<MilestoneIssue> issues) =>
        issues.Select(i => DesignIssueDocument.Meta(i.Body)?.RepoId).Select(id => DesignIdText.TryParse(id, out var shape, out _, out var n) && shape == DesignIdShape.RepoRelative ? n : 0).DefaultIfEmpty(0).Max();

    /// <summary>The written form of <paramref name="id"/> when it is a repo-relative design id (<c>TIA-DSN3</c>), else null.</summary>
    internal static string? Of(string? id) =>
        DesignIdText.TryParse(id, out var shape, out _, out _) && shape == DesignIdShape.RepoRelative ? DesignIdText.Normalise(id) : null;

    /// <summary>
    /// The sweep's migration: every design made here with a repo on GitHub and no repo id, oldest made first (then by local key), is given one, each taking first the id its own issue's meta
    /// names for this node and local key, else minted. No folder is renamed: the local key keeps answering it. A repo that does not answer is left for the next round.
    /// </summary>
    private async Task MintPendingAsync(CancellationToken cancellationToken)
    {
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = store.List().Where(d => MintRepo(d) is not null)
            .OrderBy(d => d.At ?? DateTimeOffset.MaxValue)
            .ThenBy(d => DesignIdText.TryParse(d.Id, out _, out _, out var n) ? n : int.MaxValue);
        foreach (var design in pending)
        {
            if (MintRepo(design) is not { GitHub: { } gitHub })
            {
                continue;
            }
            if (failed.Contains(gitHub))
            {
                continue;
            }
            try
            {
                if ((await MintOneAsync(design, cancellationToken).ConfigureAwait(false)).Failed)
                {
                    failed.Add(gitHub);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await Error.WriteLineAsync($"design: {design.Id} could not be given a repo id: {ex.Message}").ConfigureAwait(false);
            }
        }
    }
}
