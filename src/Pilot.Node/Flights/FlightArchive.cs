using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The archive store (PIL1083): one file per landed flight under <c>archive/flights/&lt;code&gt;.json</c> in the node's data folder, holding the
/// flight's row (with its review and review rounds), its legs and its Handled cards, and when it was archived. A light index of
/// <see cref="ArchivedFlightRow"/> is loaded at start and kept in memory, so the lists and the code lookups never open a file.
/// </summary>
/// <remarks>
/// Archiving moves: the file is written beside and moved into place first, then the node's event takes the flight out of its state, so a
/// crash between leaves a file for a flight still live, which the next archive of it overwrites (<see cref="NodeState.ArchivedFlightRows"/>
/// leaves such a row out). Nothing is deleted but the file, by an undo, once the flight is back in the state.
/// </remarks>
public sealed class FlightArchive
{
    /// <summary>Where this says what it would have said on stderr: the node's log, nothing for one built without.</summary>
    public TextWriter Error { get; set; }

    private readonly string _folder;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ArchivedFlightRow> _index = new(StringComparer.OrdinalIgnoreCase);

    // Per archived code, kept in memory only (nothing of it is written to the file): the highest flight-relative number among the flight's
    // cards and the highest node-wide c<n>. A card count never goes back down for what the archive holds (PIL1486).
    private readonly Dictionary<string, (int Flight, int NodeWide)> _marks = new(StringComparer.OrdinalIgnoreCase);

    // Archived flights per repo path (compared ignoring case, a trailing separator trimmed), kept with the index under _lock (PIL1774).
    private readonly Dictionary<string, int> _byRepo = new(StringComparer.OrdinalIgnoreCase);

    private static string? RepoKey(string? path)
    {
        var key = path?.TrimEnd('/', '\\');
        return string.IsNullOrEmpty(key) ? null : key;
    }

    private void Index(ArchivedFlightRow row)
    {
        Unindex(row.Code);
        _index[row.Code] = row;
        if (RepoKey(row.RepoPath) is { } key)
        {
            _byRepo[key] = _byRepo.GetValueOrDefault(key) + 1;
        }
    }

    private void Unindex(string code)
    {
        if (_index.Remove(code, out var old) && RepoKey(old.RepoPath) is { } key && _byRepo.TryGetValue(key, out var n))
        {
            if (n <= 1)
            {
                _byRepo.Remove(key);
            }
            else
            {
                _byRepo[key] = n - 1;
            }
        }
    }

    /// <summary>
    /// How many archived flights each repo path has, leaving out the codes <paramref name="keep"/> refuses (the live ones). Built from the
    /// per-path counts, then one off for each refused code, so no row is copied or sorted (PIL1774).
    /// </summary>
    public Dictionary<string, int> CountsByRepo(Func<string, bool> keep)
    {
        lock (_lock)
        {
            var counts = new Dictionary<string, int>(_byRepo, StringComparer.OrdinalIgnoreCase);
            foreach (var (code, row) in _index)
            {
                if (!keep(code) && RepoKey(row.RepoPath) is { } key && counts.TryGetValue(key, out var n))
                {
                    if (n <= 1)
                    {
                        counts.Remove(key);
                    }
                    else
                    {
                        counts[key] = n - 1;
                    }
                }
            }
            return counts;
        }
    }

    private void Note(ArchivedFlight archived)
    {
        int flight = 0, nodeWide = 0;
        foreach (var card in archived.Cards)
        {
            if (!CardIds.TryParse(card.Id, out var code, out var number))
            {
                continue;
            }
            if (code is null)
            {
                nodeWide = Math.Max(nodeWide, number);
            }
            else if (string.Equals(code, archived.Row.Code, StringComparison.OrdinalIgnoreCase))
            {
                flight = Math.Max(flight, number);
            }
        }
        _marks[archived.Row.Code] = (flight, nodeWide);
    }

    /// <summary>The highest <c>&lt;code&gt;c&lt;n&gt;</c> number among the archived cards of flight <paramref name="code"/> (any case); 0 when none.</summary>
    public int HighestFlightCard(string code)
    {
        lock (_lock)
        {
            return _marks.TryGetValue(code, out var m) ? m.Flight : 0;
        }
    }

    /// <summary>The highest node-wide <c>c&lt;n&gt;</c> number among every archived flight's cards; 0 when none.</summary>
    public int HighestNodeWideCard()
    {
        lock (_lock)
        {
            var max = 0;
            foreach (var m in _marks.Values)
            {
                max = Math.Max(max, m.NodeWide);
            }
            return max;
        }
    }

    /// <summary>The archive's folder in <paramref name="dataFolder"/>.</summary>
    public static string FolderIn(string dataFolder) => Path.Combine(dataFolder, "archive", "flights");

    /// <summary>
    /// Opens the archive in <paramref name="dataFolder"/>, reading the index from the files there; a file that cannot be read is left out and said to
    /// <paramref name="error"/>, which is <see cref="Error"/> from then on. It is taken here because the files are read here.
    /// </summary>
    public FlightArchive(string dataFolder, TextWriter? error = null)
    {
        Error = error ?? TextWriter.Null;
        _folder = FolderIn(dataFolder);
        if (!Directory.Exists(_folder))
        {
            return;
        }
        foreach (var file in Directory.EnumerateFiles(_folder, "*.json"))
        {
            try
            {
                var archived = JsonSerializer.Deserialize(File.ReadAllText(file), PilotJsonContext.Default.ArchivedFlight);
                if (archived is not null)
                {
                    Index(archived.Row with { RepoPath = archived.Row.RepoPath ?? archived.Flight.RepoPath });
                    Note(archived);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                Error.WriteLine($"archive: {file} is not read: {ex.Message}");
            }
        }
    }

    private string FileOf(string code)
    {
        if (code.Length == 0 || code.Any(c => !char.IsAsciiLetterOrDigit(c)))
        {
            throw new FlightException($"{code} is not a flight code");
        }
        return Path.Combine(_folder, code + ".json");
    }

    /// <summary>How many flights the archive holds.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _index.Count;
            }
        }
    }

    /// <summary>How many archived flights <paramref name="keep"/> takes by code, with no copy and no sort (#1090: the node row's count sorted every row).</summary>
    public int CountOf(Func<string, bool> keep)
    {
        lock (_lock)
        {
            var count = 0;
            foreach (var code in _index.Keys)
            {
                count += keep(code) ? 1 : 0;
            }
            return count;
        }
    }

    /// <summary>Every archived flight's light row, newest landed first.</summary>
    public ArchivedFlightRow[] Rows()
    {
        lock (_lock)
        {
            return [.. _index.Values.OrderByDescending(r => r.LandedAt ?? r.ArchivedAt).ThenBy(r => r.Code, StringComparer.Ordinal)];
        }
    }

    /// <summary>The light row of <paramref name="code"/>, or null when it is not archived.</summary>
    public ArchivedFlightRow? Find(string code)
    {
        lock (_lock)
        {
            return _index.GetValueOrDefault(code);
        }
    }

    /// <summary>Writes <paramref name="flight"/> to its file, beside and then moved into place, and into the index; one already there is replaced.</summary>
    public void Save(ArchivedFlight flight)
    {
        var file = FileOf(flight.Row.Code);
        Directory.CreateDirectory(_folder);
        var beside = file + ".tmp";
        File.WriteAllText(beside, JsonSerializer.Serialize(flight, PilotJsonContext.Default.ArchivedFlight));
        lock (_lock)
        {
            AtomicFile.Replace(beside, file);
            Index(flight.Row with { RepoPath = flight.Row.RepoPath ?? flight.Flight.RepoPath });
            Note(flight);
        }
    }

    /// <summary>The whole flight of <paramref name="code"/> from its file, or null when it is not archived (or its file is gone).</summary>
    public ArchivedFlight? Read(string code)
    {
        if (Find(code) is null)
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(FileOf(code)), PilotJsonContext.Default.ArchivedFlight);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Error.WriteLine($"archive: {code} is not read: {ex.Message}");
            return null;
        }
    }

    /// <summary>Deletes the file of <paramref name="code"/> and drops it from the index: only once the flight is back in the state.</summary>
    public void Delete(string code)
    {
        var file = FileOf(code);
        lock (_lock)
        {
            Unindex(code);
            _marks.Remove(code);
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    /// <summary>The light row a flight would be archived under, <paramref name="at"/> being the moment.</summary>
    public static ArchivedFlightRow RowOf(FlightRow flight, DateTimeOffset at) => new()
    {
        Code = flight.Code,
        Repo = flight.Repo,
        RepoPath = flight.RepoPath,
        Title = flight.Title,
        Issue = flight.Issue,
        PullRequest = flight.PullRequest,
        PullRequestUrl = flight.PullRequestUrl,
        LandedAt = flight.LandedAt,
        ArchivedAt = at,
        FoldedInto = flight.FoldedInto,
        MovedTo = flight.MovedTo?.To,
        BranchDeletedAt = flight.BranchDeletedAt,
    };
}
