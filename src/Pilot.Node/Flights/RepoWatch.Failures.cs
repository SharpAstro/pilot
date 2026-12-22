using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// What a read that throws costs (#2090): one repo's read keeps that repo's last good row with the reason, and an ask of the peers
/// that throws only loses the ask, so no one repo or peer stops the pass. The node stopping is never swallowed.
/// <para>
/// The same failure (what was read, the exception's type and message) three reads in a row raises one For you card naming everything that
/// keeps failing, updated when that changes and closed by the next read with nothing failing. The counts are kept in memory only. A git or gh
/// call that fails is a note in the repo's <see cref="RepoStatus.Errors"/>, not a failure here: it has its own cards.
/// </para>
/// </summary>
public sealed partial class RepoWatch
{
    /// <summary>The card for a read that keeps failing.</summary>
    public const string FailingCardKind = "repo-watch";

    /// <summary>How many times in a row a read fails the same way before the card is raised.</summary>
    internal const int FailuresBeforeCard = 3;

    private const string NotRead = "not read: ";
    private const string PassKey = "pass";
    private const string AskKey = "ask";
    private const string RepoKey = "repo:";

    private sealed record Failed(string Name, string Signature, string Why, int Count);

    private readonly Dictionary<string, Failed> _failing = new(PathComparer);
    private bool _failedThisPass;

    // Counts one failure and says it on the log: the whole exception for the first of a run, its message for a repeat.
    private async Task FailedAsync(string key, string name, string said, Exception ex)
    {
        var signature = $"{ex.GetType().FullName}: {ex.Message}";
        bool first;
        lock (_failing)
        {
            var count = _failing.TryGetValue(key, out var was) && was.Signature == signature ? was.Count + 1 : 1;
            _failing[key] = new Failed(name, signature, ex.Message.ReplaceLineEndings(" "), count);
            _failedThisPass = true;
            first = count == 1;
        }
        await Error.WriteLineAsync($"repo watch: {said}: {(first ? ex.ToString() : ex.Message)}");
    }

    private void Succeeded(string key)
    {
        lock (_failing)
        {
            _failing.Remove(key);
        }
    }

    private void ForgetGoneRepos(RepoInfo[] catalog)
    {
        var here = new HashSet<string>(catalog.Select(r => RepoKey + r.Path), PathComparer);
        lock (_failing)
        {
            foreach (var key in _failing.Keys.Where(k => k.StartsWith(RepoKey, StringComparison.Ordinal) && !here.Contains(k)).ToList())
            {
                _failing.Remove(key);
            }
        }
    }

    // A whole pass threw: the last good rows and their read time stay, with why on them, and the failure is counted.
    private async Task PassFailedAsync(Exception ex)
    {
        await FailedAsync(PassKey, "every repo", "a whole read failed", ex);
        try
        {
            var held = state.Repos();
            var why = ex.Message.ReplaceLineEndings(" ");
            state.PutRepos(new ReposRow
            {
                Repos = held?.Repos ?? [],
                ReadAt = held?.ReadAt,
                Since = held is null ? time.GetUtcNow() : held.Since,
                Failing = new RepoReadFailure { Why = why, Since = held?.Failing is { } f && f.Why == why ? f.Since : time.GetUtcNow() },
            });
        }
        catch (Exception write) when (write is not OutOfMemoryException)
        {
            // The row write may be what failed; the read's own exception is the one thrown.
            await Error.WriteLineAsync($"repo watch: the failure was not put on the repos row: {write.Message}");
        }
        await SettleCardAsync();
    }

    private async Task SettleCardAsync()
    {
        KeyValuePair<string, Failed>[] lasting;
        bool failed;
        lock (_failing)
        {
            lasting = [.. _failing.Where(f => f.Value.Count >= FailuresBeforeCard).OrderBy(f => f.Key, StringComparer.Ordinal)];
            failed = _failedThisPass;
        }
        try
        {
            if (lasting.Length > 0)
            {
                RaiseFailingCard(lasting);
            }
            else if (!failed && state.Cards(openOnly: true).Any(c => c.Kind == FailingCardKind))
            {
                // Not by the counts, which a restart loses: a card raised before one closes on the first good read too.
                state.CloseCardsAbout(Verbs.NodeTarget, "read again", FailingCardKind);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await Error.WriteLineAsync($"repo watch: the card for a failing read could not be kept: {ex.Message}");
        }
    }

    private void RaiseFailingCard(KeyValuePair<string, Failed>[] lasting)
    {
        var names = lasting.Where(f => f.Key.StartsWith(RepoKey, StringComparison.Ordinal)).Select(f => f.Value.Name).ToArray();
        var parts = new List<string>();
        if (lasting.Any(f => f.Key == PassKey))
        {
            parts.Add("no repo is being read");
        }
        if (names.Length > 0)
        {
            parts.Add(names.Length == 1 ? $"{names[0]} is not read" : $"{names.Length} repos are not read ({string.Join(", ", names)})");
        }
        if (lasting.Any(f => f.Key == AskKey))
        {
            parts.Add("the peers are not asked for their reads");
        }
        var title = $"The repo watch keeps failing: {string.Join("; ", parts)}";
        var detail = string.Join(" ", lasting.Select(f => $"{(f.Key.StartsWith(RepoKey, StringComparison.Ordinal) ? f.Key[RepoKey.Length..] : f.Value.Name)}: {f.Value.Why}."))
            + " The last good rows are kept and the next good read closes this card.";
        // The cause a dismissal holds by: what fails and how, never a count or an age.
        var cause = "repo watch failing: " + string.Join("; ", lasting.Select(f => $"{f.Key} {f.Value.Signature}"));
        var summary = $"Fix what stops the repo watch: {lasting[0].Value.Why}";
        CardChoice[] choices = [new CardChoice { Label = "I will fix it", Verb = Verbs.Dismiss, Target = "" }];
        var card = state.RaiseCard(CardBin.ForYou, FailingCardKind, Verbs.NodeTarget, title, detail, choices, cause: cause, summary: summary);
        if (card.State == CardState.Open)
        {
            state.UpdateCard(card.Id, title, detail, choices, null, summary: summary, cause: cause);
        }
    }

    private async Task<IReadOnlyDictionary<string, (RepoGitHubRead Read, string Peer)>> AskPeersOrNoneAsync(RepoInfo[] catalog, FlightRow[] flights, HashSet<string> tracked, DateTimeOffset now)
    {
        try
        {
            if (await AskPeersAsync(catalog, flights, tracked, now) is { } taken)
            {
                Succeeded(AskKey);
                return taken;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !_stopping.IsCancellationRequested)
        {
            // The ask only saves gh calls, so the pass reads the repos here.
            await FailedAsync(AskKey, "the ask of the peers", "the peers were not asked, reading every repo here", ex);
        }
        return new Dictionary<string, (RepoGitHubRead, string)>();
    }

    private async Task<RepoStatus> ReadOrKeepAsync(RepoInfo repo, FlightRow[] flights, DateTimeOffset now, bool catalogTracked, CancellationToken cancellationToken)
    {
        try
        {
            var read = await ReadAsync(repo, flights, now, catalogTracked, cancellationToken);
            Succeeded(RepoKey + repo.Path);
            return read;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !_stopping.IsCancellationRequested)
        {
            await FailedAsync(RepoKey + repo.Path, repo.Name, $"{repo.Path} was not read", ex);
            // A read that failed is made again next pass: a kept GitHub half would count as a good read between the failing ones.
            _gitHubHalf.TryRemove(repo.Path, out _);
            return KeptRow(repo, catalogTracked, ex.Message.ReplaceLineEndings(" "));
        }
    }

    // The repo's last good row, with its times as they were and the one line saying why it is not newer; with none, an unread row.
    private RepoStatus KeptRow(RepoInfo repo, bool catalogTracked, string why)
    {
        var last = (_latest ?? state.Repos()?.Repos ?? []).FirstOrDefault(r => PathComparer.Equals(r.Path, repo.Path));
        if (last is { Unread: false })
        {
            return last with { Errors = [.. last.Errors.Where(e => !e.StartsWith(NotRead, StringComparison.Ordinal)), $"{NotRead}{why}; this is the read of {last.UpdatedAt.ToUniversalTime():u}"] };
        }
        return new RepoStatus
        {
            Name = repo.Name,
            Path = repo.Path,
            GitHub = repo.GitHub,
            Flights = repo.Flights,
            Tracked = catalogTracked,
            Unread = true,
            HasPilotMd = File.Exists(System.IO.Path.Combine(repo.Path, RepoCatalog.MarkerFile)) ? true : null,
            Errors = [$"{NotRead}{why}"],
        };
    }
}
