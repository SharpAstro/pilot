using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// What a read that throws costs (#2090): one repo's read keeps that repo's last good row with the reason, and an ask of the peers
/// that throws only loses the ask, so no one repo or peer stops the pass. The node stopping is never swallowed.
/// </summary>
public sealed partial class RepoWatch
{
    private const string NotRead = "not read: ";

    private async Task<IReadOnlyDictionary<string, (RepoGitHubRead Read, string Peer)>> AskPeersOrNoneAsync(RepoInfo[] catalog, FlightRow[] flights, HashSet<string> tracked, DateTimeOffset now)
    {
        try
        {
            return await AskPeersAsync(catalog, flights, tracked, now);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !_stopping.IsCancellationRequested)
        {
            // The ask only saves gh calls, so the pass reads the repos here.
            await Error.WriteLineAsync($"repo watch: the peers were not asked, reading every repo here: {ex.Message}");
            return new Dictionary<string, (RepoGitHubRead, string)>();
        }
    }

    private async Task<RepoStatus> ReadOrKeepAsync(RepoInfo repo, FlightRow[] flights, DateTimeOffset now, bool catalogTracked, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAsync(repo, flights, now, catalogTracked, cancellationToken);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !_stopping.IsCancellationRequested)
        {
            await Error.WriteLineAsync($"repo watch: {repo.Path} was not read: {ex.Message}");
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
