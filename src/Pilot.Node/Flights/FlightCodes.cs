using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// How a flight is coded: the repo's prefix, the issue number, and a suffix a to e for a further flight on the same
/// issue (TIA1611, TIA1611a). Unique on the machine for good, landed flights included, so a code names one flight
/// wherever it is read; unique on the LAN comes with the peers of phase 5.
/// </summary>
public static class FlightCodes
{
    /// <summary>The suffixes a further flight on an issue takes, in order.</summary>
    public const string Suffixes = "abcde";

    /// <summary>
    /// The prefix of <paramref name="repo"/>, tried in this order: the prefix of the repo's newest flight (a live one by
    /// <see cref="FlightRow.CreatedAt"/>, any state; with none live, the archived one landed last), so an older-coded record
    /// never pulls a repo back once a later flight has another prefix; else its first three letters in capitals; else, for a
    /// dotted name, the first three letters of each later segment, then the whole segment when it is longer (a segment of
    /// fewer than three letters is skipped); else the name lengthened one letter at a time. Each candidate must not be the
    /// prefix of any flight's code, live or archived. TianWen.DAL with TIA taken is DAL, DIR.Lib is DIR, dirsync with
    /// DIR taken is DIRS, tianwen is TIA.
    /// DE1's TianWen.DAL flights TIAN1 and TIAN15 are re-coded DAL1 and DAL15 in its archive by hand, not by this code (pilot #1818, docs/store-patches/pil1818-tianwen-dal.md).
    /// </summary>
    public static string PrefixFor(string repo, IReadOnlyCollection<FlightRow> flights, IReadOnlyCollection<ArchivedFlightRow>? archived = null)
    {
        archived ??= [];
        var live = flights.Where(f => string.Equals(f.Repo, repo, StringComparison.OrdinalIgnoreCase)).OrderByDescending(f => f.CreatedAt).FirstOrDefault();
        if (live is not null)
        {
            return PrefixOf(live.Code);
        }
        var past = archived.Where(a => string.Equals(a.Repo, repo, StringComparison.OrdinalIgnoreCase)).OrderByDescending(a => a.LandedAt ?? a.ArchivedAt).FirstOrDefault();
        if (past is not null)
        {
            return PrefixOf(past.Code);
        }

        // An archived flight keeps its code for good: its prefix is as taken as a live one's.
        var taken = flights.Select(f => PrefixOf(f.Code)).Concat(archived.Select(a => PrefixOf(a.Code))).ToHashSet(StringComparer.Ordinal);
        var letters = Letters(repo);
        if (letters.Length < 2)
        {
            letters = "FL" + letters;
        }
        if (letters.Length >= 3 && !taken.Contains(letters[..3]))
        {
            return letters[..3];
        }
        foreach (var segment in repo.Split('.').Skip(1).Select(Letters).Where(s => s.Length >= 3))
        {
            if (!taken.Contains(segment[..3]))
            {
                return segment[..3];
            }
            if (segment.Length > 3 && !taken.Contains(segment))
            {
                return segment;
            }
        }
        for (var length = Math.Min(4, letters.Length); length <= letters.Length; length++)
        {
            if (!taken.Contains(letters[..length]))
            {
                return letters[..length];
            }
        }
        for (var extra = 'A'; ; extra++)
        {
            if (!taken.Contains(letters + extra))
            {
                return letters + extra;
            }
        }
    }

    private static string Letters(string name) => new([.. name.Where(char.IsAsciiLetter).Select(char.ToUpperInvariant)]);

    /// <summary>The code for a new flight on <paramref name="issue"/>, or null when it and its five suffixes are all taken.</summary>
    public static string? Next(string prefix, int issue, IReadOnlyCollection<FlightRow> flights, IReadOnlyCollection<ArchivedFlightRow>? archived = null)
    {
        var codes = flights.Select(f => f.Code).Concat((archived ?? []).Select(a => a.Code)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plain = $"{prefix}{issue}";
        if (!codes.Contains(plain))
        {
            return plain;
        }
        foreach (var suffix in Suffixes)
        {
            if (!codes.Contains(plain + suffix))
            {
                return plain + suffix;
            }
        }
        return null;
    }

    /// <summary>The letters a code starts with: TIA of TIA1611a.</summary>
    public static string PrefixOf(string code)
    {
        var end = 0;
        while (end < code.Length && char.IsAsciiLetter(code[end]))
        {
            end++;
        }
        return code[..end];
    }
}
