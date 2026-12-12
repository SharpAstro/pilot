using System.Text.RegularExpressions;

namespace Pilot.Node.Flights;

/// <summary>
/// A reviewer's report read for its headings: <c>Blocking</c> (what must change before the merge), <c>Not blocking</c>
/// (nits and suggestions, noted and left to the watchtower's small fixes) and <c>Human verification</c> (checks only a person can
/// make, each item kept whole with its detail lines; they never block). A report with none of these headings is the older, plain
/// kind, and every finding in it is taken as blocking.
/// </summary>
public sealed partial record ReviewFindings(bool Structured, IReadOnlyList<string> Blocking, IReadOnlyList<string> NotBlocking, IReadOnlyList<string> HumanVerification)
{
    /// <summary>Whether a <c>changes</c> report names a finding that blocks: a plain report does, a structured one only if its Blocking part has one.</summary>
    public bool HasBlocking => !Structured || Blocking.Count > 0;

    /// <summary>
    /// The files the Blocking findings name, repo-relative with forward slashes, once each (ignoring case): every path-like token with a
    /// file extension in the Blocking section (items and their indented detail lines), or in the whole report when it is plain. A type
    /// or method name with no extension is not a file. What is named only under Not blocking or Human verification is not here.
    /// The types named in backticks (<see cref="BlockingTypes"/>) and the test files of named files and types count as touching too.
    /// </summary>
    public IReadOnlyList<string> BlockingFiles { get; init; } = [];

    /// <summary>
    /// The type names the Blocking section (items and detail lines; the whole report when plain) puts in backticks: a C# identifier or a
    /// dotted name of identifiers (<c>TurnOutage.EndedEarly</c> gives <c>TurnOutage</c> and <c>EndedEarly</c>), each segment kept only when
    /// it starts upper-case, once each ignoring case. A file token, a span holding code (spaces, parentheses, operators, generics) or a
    /// hyphen gives none. A changed file named after one of them, or its test file, touches the findings (see <see cref="Touches"/>).
    /// It is not stored; it is read from the report.
    /// </summary>
    public IReadOnlyList<string> BlockingTypes { get; init; } = [];

    /// <summary>
    /// Whether a changed path (repo-relative) is one a blocking finding names: it equals a named path (ignoring case), or a named bare
    /// file name (no <c>/</c>) is its last segment. It also touches when its file name (without extension) is a named type or starts with
    /// "Type." (a partial file), or is "&lt;Stem&gt;Tests" for the stem of a named repo-relative file or for a named type (the test file of
    /// what the finding names; not the reverse). The caller checks <see cref="BlockingFiles"/>.Count first: a round whose findings
    /// name no file is never gated.
    /// </summary>
    public bool Touches(IEnumerable<string> changed)
    {
        foreach (var raw in changed)
        {
            var path = raw.Trim().Replace('\\', '/');
            var last = path[(path.LastIndexOf('/') + 1)..];
            var stem = Path.GetFileNameWithoutExtension(last);
            foreach (var type in BlockingTypes)
            {
                if (string.Equals(stem, type, StringComparison.OrdinalIgnoreCase)
                    || stem.StartsWith(type + ".", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(stem, type + "Tests", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            foreach (var named in BlockingFiles)
            {
                if (!IsRepoRelative(named))
                {
                    continue;
                }
                if (string.Equals(named, path, StringComparison.OrdinalIgnoreCase)
                    || (!named.Contains('/') && string.Equals(named, last, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
                if (string.Equals(stem, Path.GetFileNameWithoutExtension(named) + "Tests", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        return false;
    }

    // A rooted path ("/x.cs", "C:/x.cs") or one that climbs out ("../x.cs") is not in the repo, so it names no changed path.
    private static bool IsRepoRelative(string named)
        => !named.StartsWith('/') && !(named.Length > 1 && named[1] == ':') && !named.Split('/').Contains("..");

    [GeneratedRegex(@"[\w.\-/\\]+\.(?:csproj|slnx|targets|props|yaml|json|ps1|yml|sln|txt|xml|toml|html|css|cs|md|sh|py|js|ts)(?!\w)(?::\d+(?::\d+)?)?")]
    private static partial Regex FileToken();

    [GeneratedRegex(@"`([^`\r\n]+)`")]
    private static partial Regex BacktickSpan();

    [GeneratedRegex(@"^[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*$")]
    private static partial Regex DottedName();

    private static IReadOnlyList<string> TypesIn(IEnumerable<string> lines)
    {
        var types = new List<string>();
        foreach (var line in lines)
        {
            foreach (Match m in BacktickSpan().Matches(line))
            {
                var span = m.Groups[1].Value.Trim();
                var file = FileToken().Match(span);
                if ((file.Success && file.Length == span.Length) || !DottedName().IsMatch(span))
                {
                    continue;
                }
                // A fully qualified name (Pilot.Node.Flights.ReviewFindings.Touches) leads with namespace segments, which are
                // not types: only the last two segments (the type, or the type and its member) can be one.
                var segments = span.Split('.');
                foreach (var segment in segments[Math.Max(0, segments.Length - 2)..])
                {
                    if (char.IsAsciiLetterUpper(segment[0]) && !types.Contains(segment, StringComparer.OrdinalIgnoreCase))
                    {
                        types.Add(segment);
                    }
                }
            }
        }
        return types;
    }

    private static IReadOnlyList<string> FilesIn(IEnumerable<string> lines)
    {
        var files = new List<string>();
        foreach (var line in lines)
        {
            foreach (Match m in FileToken().Matches(line))
            {
                var token = m.Value;
                var colon = token.IndexOf(':');
                if (colon > 0)
                {
                    token = token[..colon];
                }
                token = token.Replace('\\', '/');
                while (token.StartsWith("./", StringComparison.Ordinal))
                {
                    token = token[2..];
                }
                if (token.Length > 0 && !files.Contains(token, StringComparer.OrdinalIgnoreCase))
                {
                    files.Add(token);
                }
            }
        }
        return files;
    }

    /// <summary>
    /// The Not blocking items the node took as CI's status, not notes (pilot #1699): "CI had not finished when I read it". They stay in
    /// the report as written but are not in <see cref="NotBlocking"/>, so they hold nothing, plan no review-notes leg and count toward no cap.
    /// </summary>
    public IReadOnlyList<string> CiStatusNotes { get; init; } = [];

    /// <summary>
    /// Whether a finding only reports CI as pending, running, queued, in progress or not finished, and names no fault besides: a status
    /// the node's CI gate already waits on, never a finding. Conservative: a line that says CI failed, or names a file or a fault, is not one.
    /// </summary>
    public static bool IsCiStatusNote(string text)
    {
        var item = text.Trim().TrimStart('-', '*', '+', ' ');
        if (item.Length == 0 || item.Length > 240 || item.Contains('\n') || !CiWord().IsMatch(item) || !CiPending().IsMatch(item))
        {
            return false;
        }
        return !CiFault().IsMatch(item) && !FileToken().IsMatch(item);
    }

    [GeneratedRegex(@"\bCI\b|continuous integration|GitHub Actions|\bthe checks\b")]
    private static partial Regex CiWord();

    [GeneratedRegex(@"\b(?:pending|queued|in progress|(?:still|not yet|yet to)\s+(?:running|finished|complete[d]?|done|green|in)|(?:had\s+not|hadn'?t|has\s+not|hasn'?t|not)\s+(?:yet\s+)?(?:finished|completed?|ended|run)|running|waiting)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CiPending();

    [GeneratedRegex(@"\b(?:fail\w*|red|errors?|broke\w*|regress\w*|bugs?|timed?\s*out|timeouts?|cancel\w*|flak\w*|slow\w*|hang\w*|should|must|missing|wrong)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CiFault();

    public static ReviewFindings Read(string report)
    {
        var blockingLines = new List<string>();
        var blocking = new List<string>();
        var notBlocking = new List<string>();
        var human = new List<string>();
        List<string>? into = null;
        var structured = false;
        foreach (var raw in report.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (Heading(line) is { } name)
            {
                var lower = name.ToLowerInvariant();
                if (lower.StartsWith("not blocking", StringComparison.Ordinal) || lower.StartsWith("non-blocking", StringComparison.Ordinal) || lower.StartsWith("non blocking", StringComparison.Ordinal))
                {
                    into = notBlocking;
                    structured = true;
                }
                else if (lower.StartsWith("human verification", StringComparison.Ordinal))
                {
                    into = human;
                    structured = true;
                }
                else if (lower.StartsWith("blocking", StringComparison.Ordinal))
                {
                    into = blocking;
                    structured = true;
                }
                else
                {
                    into = null;
                }
                continue;
            }
            if (ReferenceEquals(into, blocking))
            {
                blockingLines.Add(line);
            }
            if (into is not null && IsItem(line) && !SaysNone(line))
            {
                into.Add(line.Trim());
            }
            else if (ReferenceEquals(into, human) && human.Count > 0 && line.Length > 0 && char.IsWhiteSpace(line[0]) && line.Trim().Length > 0)
            {
                // A human check is filed whole: its indented Do: and Done when: lines stay with it.
                human[^1] += "\n" + line.Trim();
            }
        }
        var ciStatus = notBlocking.Where(IsCiStatusNote).ToList();
        notBlocking.RemoveAll(n => IsCiStatusNote(n));
        return new ReviewFindings(structured, blocking, notBlocking, human) { CiStatusNotes = ciStatus, BlockingFiles = FilesIn(structured ? blockingLines : report.Split('\n')), BlockingTypes = TypesIn(structured ? blockingLines : report.Split('\n')) };
    }

    // "## Blocking", "**Not blocking**" or "Not blocking:" on a line of its own.
    internal static string? Heading(string line)
    {
        var text = line.Trim();
        if (text.StartsWith('#'))
        {
            return text.TrimStart('#').Trim().Trim('*', ':', ' ');
        }
        if (text.Length > 4 && text.StartsWith("**", StringComparison.Ordinal) && text.EndsWith("**", StringComparison.Ordinal))
        {
            return text.Trim('*', ':', ' ');
        }
        var bare = text.TrimEnd(':').Trim();
        return bare.Equals("blocking", StringComparison.OrdinalIgnoreCase) || bare.Equals("not blocking", StringComparison.OrdinalIgnoreCase) || bare.Equals("human verification", StringComparison.OrdinalIgnoreCase) ? bare : null;
    }

    /// <summary>
    /// Whether an item says there is nothing under its heading ("- None new. The diff since ... is the test only", "- Nothing",
    /// "- No new notes"): no finding, so no point to make. PIL1252 ran 20 review-notes rounds on one such line, each read as a note.
    /// </summary>
    internal static bool SaysNone(string line)
    {
        var text = line.Trim().TrimStart('-', '*', '+', ' ').Trim('*', '_', ' ');
        var match = NoneItem().Match(text);
        return match.Success;
    }

    // "None", "None new", "Nothing (new)", "No (new) notes|findings|points|issues", "N/A", alone or ended by punctuation before an explanation.
    [GeneratedRegex(@"^(?:none(?:\s+new)?|nothing(?:\s+new)?(?:\s+to\s+(?:add|report|note))?|no\s+(?:new\s+|further\s+|other\s+)?(?:notes?|findings?|points?|issues?|nits?)|n/?a)\s*(?:$|[.,;:(\u2014-])", RegexOptions.IgnoreCase)]
    private static partial Regex NoneItem();

    private static bool IsItem(string line)
    {
        // Only a top-level item is a finding; what is indented under it is its detail.
        if (line.Length < 2 || char.IsWhiteSpace(line[0]))
        {
            return false;
        }
        return line[0] is '-' or '*' or '+' || (char.IsAsciiDigit(line[0]) && line.IndexOf(". ", StringComparison.Ordinal) is > 0 and <= 3);
    }
}
