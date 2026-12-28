using System.Globalization;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The facts that settle a card (<see cref="CardRow.SettledBy"/>, pilot #2220): how one is typed, and whether it holds. A fact holds only where the node
/// reads it: what cannot be read is never a yes.
/// </summary>
public sealed partial class CardFacts(NodeState state, IGitHub github, Func<RepoInfo[]> repos)
{
    /// <summary>The forms a raise takes, as a refusal names them.</summary>
    public const string Forms = "flight:<repo>#<n>, merged:<owner/repo>#<n>, closed:<repo>#<n> or landed:<CODE>";

    /// <summary>The peers' flights of an issue (<see cref="FlightCommander.FlownByPeerAsync"/>); null asks none.</summary>
    public Func<string, WorkItem, CancellationToken, Task<FlightCommander.PeerFlight?>>? FlownByPeer { get; init; }

    [GeneratedRegex(@"^(flight|merged|closed):([^#\s]+)#(\d{1,9})$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex WithNumber();

    [GeneratedRegex(@"^landed:([A-Z]+\d+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Landing();

    /// <summary><paramref name="given"/> as a fact, or why it is refused (with the forms).</summary>
    public (CardFact? Fact, string? Refusal) Parse(string given)
    {
        given = given.Trim();
        if (Landing().Match(given) is { Success: true } landing)
        {
            return (new CardFact { Kind = CardFact.Landed, Code = landing.Groups[1].Value.ToUpperInvariant() }, null);
        }
        var match = WithNumber().Match(given);
        if (!match.Success || !int.TryParse(match.Groups[3].Value, CultureInfo.InvariantCulture, out var number) || number <= 0)
        {
            return (null, $"--settled-by {given}: not a fact. It takes {Forms}");
        }
        var kind = match.Groups[1].Value.ToLowerInvariant();
        var name = match.Groups[2].Value;
        if (kind == CardFact.Merged && !name.Contains('/', StringComparison.Ordinal))
        {
            return (null, $"--settled-by {given}: merged takes the repo's owner/name. It takes {Forms}");
        }
        var known = repos();
        RepoInfo? repo;
        try
        {
            repo = RepoByName.Find(known, name);
        }
        catch (FlightException ex)
        {
            return (null, $"--settled-by {given}: {ex.Message}. It takes {Forms}");
        }
        if (repo is null)
        {
            var tracked = known.Length == 0 ? "none" : string.Join(", ", known.Select(r => r.Name));
            return (null, $"--settled-by {given}: {name} is no repo this node tracks (it tracks {tracked}). It takes {Forms}");
        }
        return (new CardFact { Kind = kind, Repo = repo.GitHub ?? repo.Name, Number = number }, null);
    }

    /// <summary>One read of the repo roots, made when the first fact of a look needs it.</summary>
    public Lazy<RepoInfo[]> Scan() => new(repos);

    /// <summary>The line a card ends with, saying what closes it.</summary>
    public static string ClosedWhen(CardFact fact) => fact.Kind switch
    {
        CardFact.Flight => $"Closes by itself once a flight flies {fact.Repo}#{Text(fact.Number)}.",
        CardFact.Merged => $"Closes by itself once {fact.Repo}#{Text(fact.Number)} has merged.",
        CardFact.Closed => $"Closes by itself once issue {fact.Repo}#{Text(fact.Number)} is closed.",
        _ => $"Closes by itself once {fact.Code} has landed.",
    };

    /// <summary>
    /// The sentence of the fact when it holds, else null. <paramref name="since"/> is when the card was raised: a flight on the issue counts while it has not landed,
    /// or when it was made after that. With <paramref name="askOutside"/> false only what the node holds is read; true asks GitHub and the peers too.
    /// </summary>
    /// <param name="scanned">The repos as one look already read them (<see cref="Scan"/>); null reads them for this fact.</param>
    public async Task<string?> HoldsAsync(CardFact fact, DateTimeOffset since, bool askOutside, CancellationToken cancellationToken, Lazy<RepoInfo[]>? scanned = null)
    {
        if (fact.Kind == CardFact.Landed)
        {
            // Moved to another node or folded into another flight reads Landed, but its work still flies.
            return fact.Code is { } code
                && (state.Flights().Any(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase) && f is { State: FlightState.Landed, MovedTo: null, FoldedInto: null })
                    || state.ArchivedRow(code) is { MovedTo: null, FoldedInto: null })
                ? $"{code} landed" : null;
        }
        // Only GitHub says an issue is closed, so a look that does not ask has nothing to read.
        if (fact is not { Repo: { } name, Number: { } number } || fact.Kind == CardFact.Closed && !askOutside)
        {
            return null;
        }
        RepoInfo? repo;
        try
        {
            repo = RepoByName.Find(scanned?.Value ?? repos(), name);
        }
        catch (FlightException)
        {
            return null;
        }
        try
        {
            return fact.Kind switch
            {
                CardFact.Flight => await FlownAsync(repo, name, number, since, askOutside, cancellationToken),
                CardFact.Merged => await MergedAsync(repo, name, number, askOutside, cancellationToken),
                CardFact.Closed => repo is not null && await github.IssueNowAsync(repo.Path, number, cancellationToken) is { Open: false }
                    ? $"issue {name}#{Text(number)} is closed" : null,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is FlightException or HttpRequestException or IOException or TimeoutException
            || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<string?> FlownAsync(RepoInfo? repo, string name, int number, DateTimeOffset since, bool askOutside, CancellationToken cancellationToken)
    {
        var flies = state.Flights().FirstOrDefault(f => f.Tracker == TrackerKind.GitHub
            && (f.Issue == number || f.FoldedIn.Any(i => i.Number == number))
            && (repo is null ? string.Equals(f.Repo, name, StringComparison.OrdinalIgnoreCase) : FlightCommander.SamePath(f.RepoPath, repo.Path))
            && (f.State != FlightState.Landed || f.CreatedAt > since));
        if (flies is not null)
        {
            return $"{flies.Code} flies {name}#{Text(number)}";
        }
        if (askOutside && repo is not null && FlownByPeer is { } peers
            && await peers(repo.Path, new WorkItem(TrackerKind.GitHub, number), cancellationToken) is { } peer)
        {
            return $"{peer.Node}'s {peer.Code} flies {name}#{Text(number)}";
        }
        return null;
    }

    private async Task<string?> MergedAsync(RepoInfo? repo, string name, int number, bool askOutside, CancellationToken cancellationToken)
    {
        if (HeldMerged(name, repo?.Name, number))
        {
            return $"{name}#{Text(number)} merged";
        }
        return askOutside && string.Equals((await github.PullRequestOfAsync(name, number, cancellationToken)).State, "MERGED", StringComparison.OrdinalIgnoreCase)
            ? $"{name}#{Text(number)} merged on GitHub" : null;
    }

    // What the merge queue's tracker already holds. Not the Pull requests list: it may be another node's read.
    private bool HeldMerged(string gitHub, string? folder, int number) =>
        state.Merges().Any(m => m.Pr == number && m.State == MergeEntryState.Merged
            && (string.Equals(m.Repo, gitHub, StringComparison.OrdinalIgnoreCase) || string.Equals(m.Repo, folder, StringComparison.OrdinalIgnoreCase)));

    private static string Text(int? number) => number?.ToString(CultureInfo.InvariantCulture) ?? "?";
}
