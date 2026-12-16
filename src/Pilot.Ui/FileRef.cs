using System.Text;
using System.Text.RegularExpressions;

namespace Pilot.Ui;

/// <summary>
/// A file the watchtower's words name (PIL1860): a path, absolute or relative to a repo checkout, with an optional line and column. It is read from the
/// words by their shape alone (never from the disk, so drawing a chat reads nothing), carried through Markdown as a <c>file:</c> URL
/// (<c>file:///C:/a/b.cs#L12C3</c>, <c>file:src/Foo.cs#L12</c>) and read back from the click. The path always has forward slashes. A reference only
/// says which file to look at: what opens it is <see cref="EditorOpen"/>, and never the shell.
/// </summary>
internal readonly partial record struct FileRef(string Path, int? Line = null, int? Column = null)
{
    private const string Name = @"[A-Za-z0-9_@+~-][A-Za-z0-9_@+~.-]*\.[A-Za-z][A-Za-z0-9]*";
    private const string Segment = @"[A-Za-z0-9_@+~.-]+";
    private const string Tail = @"(?::(?<line>[0-9]{1,7})(?::(?<col>[0-9]{1,5}))?)?(?![A-Za-z0-9_/\\])";

    // An absolute Windows path (a drive) or POSIX path (one slash, never the two of a network address), then any directories and the name.
    [GeneratedRegex(@"\G(?<root>[A-Za-z]:[\\/]|/(?!/))(?<path>(?:" + Segment + @"[\\/])*" + Name + ")" + Tail)]
    private static partial Regex Absolute();

    // A relative path has at least one directory: a lone name is a word of the sentence.
    [GeneratedRegex(@"\G(?<path>(?:" + Segment + @"[\\/])+" + Name + ")" + Tail)]
    private static partial Regex Relative();

    [GeneratedRegex(@"^L(?<line>[0-9]{1,7})(?:C(?<col>[0-9]{1,5}))?$")]
    private static partial Regex Fragment();

    [GeneratedRegex(@"^[A-Za-z]:/")]
    private static partial Regex Drive();

    [GeneratedRegex(@"^[A-Za-z]:(?!/)")]
    private static partial Regex DriveWithoutSlash();

    /// <summary>Whether the path names a place on its own (a drive or a root) rather than one in a repo's checkout.</summary>
    public bool IsAbsolute => Path.StartsWith('/') || Drive().IsMatch(Path);

    /// <summary>The words a link shows: the path and its line and column.</summary>
    public string Words => Path + (Line is { } line ? $":{line}{(Column is { } column ? $":{column}" : "")}" : "");

    /// <summary>
    /// The file reference starting at <paramref name="start"/> of <paramref name="s"/>, read by shape: an absolute Windows or POSIX path, or a relative
    /// <c>dir/name.ext</c>, whose last part has an extension starting with a letter, with an optional <c>:line</c> and <c>:line:col</c>. The length is what
    /// the reference took, and the text of it is what the sentence said. A relative path whose first directory is a lower-case dotted name
    /// (<c>example.org/x.html</c>, <c>e.g./i.e</c>) is a web address or an abbreviation, not a file; <c>Pilot.Ui/x.cs</c> and <c>.github/x.md</c> are files.
    /// </summary>
    public static bool TryRead(string s, int start, out FileRef file, out int length)
    {
        file = default;
        length = 0;
        var m = Absolute().Match(s, start);
        if (!m.Success)
        {
            m = Relative().Match(s, start);
            if (!m.Success || HostLike(m.Groups["path"].Value) || NamesAnOrgRepo(m))
            {
                return false;
            }
        }
        var path = (m.Groups["root"].Value + m.Groups["path"].Value).Replace('\\', '/');
        file = new FileRef(path, Number(m.Groups["line"]), Number(m.Groups["col"]));
        length = m.Length;
        return true;
    }

    private static int? Number(Group g) => g.Success && int.TryParse(g.Value, out var n) && n > 0 ? n : null;

    // SharpAstro/DIR.Lib has the shape of dir/name.ext: two parts, no line, and an extension that starts with a capital (a repository's name, not a file's).
    private static bool NamesAnOrgRepo(Match m)
    {
        var path = m.Groups["path"].Value;
        return !m.Groups["line"].Success && path.Count(c => c is '/' or '\\') == 1 && path.LastIndexOf('.') is var dot and >= 0 && dot + 1 < path.Length && char.IsAsciiLetterUpper(path[dot + 1]);
    }

    private static bool HostLike(string path)
    {
        var first = path.AsSpan(0, path.AsSpan().IndexOfAny('/', '\\'));
        return first.Length > 0 && first[0] != '.' && first.Contains('.') && first.IndexOfAnyInRange('A', 'Z') < 0;
    }

    /// <summary>The <c>file:</c> URL this reference travels as through a Markdown link: each path part escaped, the line and column in the fragment.</summary>
    public string Url
    {
        get
        {
            // file:///C:/a.cs for a drive, file:///a.cs for a root, file:src/a.cs for a path in a checkout; each part escaped, so a space or a bracket stays in the target.
            var escaped = string.Join('/', (Drive().IsMatch(Path) ? Path[3..] : Path).Split('/').Select(Uri.EscapeDataString));
            var sb = new StringBuilder(Drive().IsMatch(Path) ? $"file:///{Path[..2]}/" : Path.StartsWith('/') ? "file://" : "file:");
            sb.Append(Path.StartsWith('/') ? "/" + string.Join('/', Path[1..].Split('/').Select(Uri.EscapeDataString)) : escaped);
            if (Line is { } line)
            {
                sb.Append("#L").Append(line);
                if (Column is { } column)
                {
                    sb.Append('C').Append(column);
                }
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// The reference a <c>file:</c> URL names, or false for anything else (another scheme, a host, a query, a control character). Needs no extension:
    /// a link the watchtower wrote itself may name <c>Makefile</c>. A fragment <c>#L12</c> or <c>#L12C3</c> gives the line and column.
    /// </summary>
    public static bool TryFromUrl(string url, out FileRef file)
    {
        file = default;
        if (!url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var rest = url[5..];
        int? line = null, column = null;
        if (rest.IndexOf('#') is var hash and >= 0)
        {
            if (Fragment().Match(rest[(hash + 1)..]) is not { Success: true } f)
            {
                return false;
            }
            (line, column) = (Number(f.Groups["line"]), Number(f.Groups["col"]));
            rest = rest[..hash];
        }
        if (rest.Contains('?'))
        {
            return false;
        }
        var absolute = false;
        if (rest.StartsWith("//", StringComparison.Ordinal))
        {
            // No host: file:///path. A network address (file://host/path) is not a file on this machine.
            if (!rest.StartsWith("///", StringComparison.Ordinal))
            {
                return false;
            }
            rest = rest[3..];
            absolute = true;
        }
        string path;
        try
        {
            path = Uri.UnescapeDataString(rest).Replace('\\', '/');
        }
        catch (UriFormatException)
        {
            return false;
        }
        // After unescaping: %2F%2Fhost and %5C%5Chost are a network share, which a check on the disk would contact; C:x.cs is a drive's own current folder.
        if (path.Length == 0 || path.Any(char.IsControl) || path.StartsWith("//", StringComparison.Ordinal) || DriveWithoutSlash().IsMatch(path))
        {
            return false;
        }
        if (absolute && !Drive().IsMatch(path))
        {
            path = "/" + path.TrimStart('/');
        }
        file = new FileRef(path, line, column);
        return true;
    }
}
