using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Pilot.Contracts;

/// <summary>The three shapes a design id has.</summary>
public enum DesignIdShape
{
    /// <summary>The node-wide <c>DSN-3</c>: a design with no repo, and every design's local key (its folder, from the node's counter).</summary>
    Local,

    /// <summary>The repo-relative <c>TIA-DSN3</c>: the repo's prefix (letters), <c>-DSN</c> and a number.</summary>
    RepoRelative,

    /// <summary>The mirror's <c>GH-&lt;owner&gt;-&lt;repo&gt;-&lt;n&gt;</c>, a design read from its GitHub issue.</summary>
    Mirror,
}

/// <summary>
/// The one reading of a design id (#1502), for the store, CLI, MCP and GUI. Three shapes: the node-wide <c>DSN-3</c>, the repo-relative
/// <c>TIA-DSN3</c> (the repo's prefix, <c>-DSN</c>, a number) and the mirror's <c>GH-owner-repo-3</c>. A repo-relative design id has the
/// dash, as the owner wrote it; a card id (<see cref="CardIds"/>) stays <c>TIA2123c1</c>. They differ on purpose: a card's flight code ends in
/// digits that part it from the <c>c</c>, while a design id has only the repo's letters, so the dash parts them (<c>TIADSN3</c> would not read).
/// </summary>
public static partial class DesignIdText
{
    /// <summary>The pattern text of a design id of any shape, for another regex to embed (no anchors, no capturing groups).</summary>
    public const string Pattern = @"(?:[A-Za-z]+-)?[Dd][Ss][Nn]-?[0-9]+|GH-[A-Za-z0-9._-]+";

    [GeneratedRegex(@"^(?:(?<prefix>[A-Za-z]+)-)?DSN(?<dash>-)?(?<number>[0-9]+)\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Whole();

    /// <summary>Whether <paramref name="text"/> is exactly one design id of any shape.</summary>
    public static bool IsDesignId([NotNullWhen(true)] string? text) => TryParse(text, out _, out _, out _);

    /// <summary>
    /// Reads <paramref name="id"/> (any case, surrounding space ignored). <paramref name="prefix"/> is the repo prefix in capitals for a
    /// repo-relative id, the owner-repo part for a mirror id as written, else null; <paramref name="number"/> is the count (0 for a mirror id that has none).
    /// </summary>
    public static bool TryParse([NotNullWhen(true)] string? id, out DesignIdShape shape, out string? prefix, out int number)
    {
        shape = DesignIdShape.Local;
        prefix = null;
        number = 0;
        var text = id?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }
        // A repo-relative id is read first, so a repo whose prefix is GH has GH-DSN3, never a mirror id: a mirror's GH-owner-repo-3 has an owner and a repo, which GH-DSN3 does not.
        if (text.Length > 3 && text.StartsWith("GH-", StringComparison.OrdinalIgnoreCase) && !Whole().IsMatch(text) && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_'))
        {
            shape = DesignIdShape.Mirror;
            prefix = text[3..];
            var last = text.LastIndexOf('-');
            _ = int.TryParse(text.AsSpan(last + 1), NumberStyles.None, CultureInfo.InvariantCulture, out number);
            return true;
        }
        if (Whole().Match(text) is not { Success: true } m
            || !int.TryParse(m.Groups["number"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out number) || number <= 0)
        {
            number = 0;
            return false;
        }
        var hasPrefix = m.Groups["prefix"].Success;
        // DSN3 with no dash and no prefix is not an id; TIADSN3 parses as prefix-less with letters, so refuse it by the dash rule below.
        if (hasPrefix ? m.Groups["dash"].Success : !m.Groups["dash"].Success)
        {
            number = 0;
            return false;
        }
        shape = hasPrefix ? DesignIdShape.RepoRelative : DesignIdShape.Local;
        prefix = hasPrefix ? m.Groups["prefix"].Value.ToUpperInvariant() : null;
        return true;
    }

    /// <summary>The written form: <c>DSN-3</c>, <c>TIA-DSN3</c> in capitals, <c>GH-</c> then the rest as given; null when <paramref name="id"/> is no design id.</summary>
    public static string? Normalise(string? id)
    {
        if (!TryParse(id, out var shape, out var prefix, out var number))
        {
            return null;
        }
        return shape switch
        {
            DesignIdShape.Local => Local(number),
            DesignIdShape.RepoRelative => RepoRelative(prefix ?? throw new InvalidOperationException("a repo-relative design id with no prefix"), number),
            _ => "GH-" + prefix,
        };
    }

    /// <summary>The node-wide id: <c>DSN-3</c>.</summary>
    public static string Local(int number) => string.Create(CultureInfo.InvariantCulture, $"DSN-{number}");

    /// <summary>The repo-relative id of design <paramref name="number"/> of the repo with <paramref name="prefix"/>: <c>TIA-DSN3</c>.</summary>
    public static string RepoRelative(string prefix, int number) => string.Create(CultureInfo.InvariantCulture, $"{prefix.ToUpperInvariant()}-DSN{number}");
}
