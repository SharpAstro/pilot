using System.Text;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The watchtower's Markdown with its references made links before it is parsed (PIL1860): a <c>pilot://</c> link becomes a link worded by its card
/// id or flight code, a PR (its GitHub URL, or <c>owner/repo#n</c>) a link worded <c>owner/repo#n</c> that opens the PR's page, any other bare web
/// address a link of itself, and a Markdown link to a web page gets the away mark after its words. What leaves the app reads with
/// <see cref="Followable.Away"/>; a card link does not. Fenced code blocks, existing link targets, images, reference definitions and
/// <c>&lt;autolinks&gt;</c> are left as they are; a file (a path by its shape, or a <c>file:</c> link) is a link carrying <see cref="FileRef.Url"/>, with the away mark; an inline code span holding exactly one reference becomes a link around that span. One pure
/// rewrite of text, run inside the parse that is cached once per entry, so nothing runs per frame.
/// </summary>
internal static partial class ChatLinks
{
    // Follow-up filed for the generic web-URL part (the bare http(s) case below), which DIR.Lib could own: SharpAstro/DIR.Lib "Markdown: GFM bare-URL
    // autolinks". The pilot: and PR forms stay here for good.

    [GeneratedRegex(@"\G([A-Za-z0-9][A-Za-z0-9._-]*)/([A-Za-z0-9][A-Za-z0-9._-]*)#([1-9][0-9]{0,8})(?![A-Za-z0-9_])")]
    private static partial Regex OwnerRepoNumber();

    // A fence at any indentation and after quote marks and list markers (DIR.Lib takes a list item's indentation off before it looks for a fence, so a
    // fence under a bullet is code too): `> `, `- `, `* `, `+ `, `1. ` and `1) `, then the three marks or more.
    [GeneratedRegex(@"^[ \t]*(?:>[ \t]*|(?:[-*+]|[0-9]{1,9}[.)])[ \t]+)*(`{3,}|~{3,})(?<info>.*)$")]
    private static partial Regex FenceOpen();

    // The closing line of a fence: its indentation and quote marks, then the same mark, as long or longer, and nothing else.
    [GeneratedRegex(@"^[ \t>]*(`{3,}|~{3,})[ \t]*$")]
    private static partial Regex FenceClose();

    // A Windows drive path with spaces in it (C:\Program Files\x\y.cs:3): left whole as words, never cut at its first space into a wrong relative link.
    [GeneratedRegex(@"\G[A-Za-z]:[\\/][^\r\n:*?""<>|]*?\.[A-Za-z][A-Za-z0-9]*(?::[0-9]{1,7}(?::[0-9]{1,5})?)?(?![A-Za-z0-9_/\\])")]
    private static partial Regex DrivePathWithSpaces();

    // Extensions of a source or document file: a name with one before the # of owner/repo#n is a file and a line, not a repository.
    private static readonly HashSet<string> FileExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "cs", "csproj", "slnx", "sln", "md", "txt", "json", "yml", "yaml", "toml", "xml", "html", "css", "js", "ts", "tsx", "py", "ps1", "sh", "c", "h", "cpp", "hpp", "swift", "rs", "go", "java", "kt",
    };

    /// <summary><paramref name="markdown"/> with its references as links; the same text where it holds none.</summary>
    public static string Rewrite(string markdown)
    {
        if (markdown.Length == 0)
        {
            return markdown;
        }
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        var fence = "";
        for (var n = 0; n < lines.Length; n++)
        {
            var line = lines[n];
            if (fence.Length > 0)
            {
                // Closes on the same mark, at least as long, and nothing else on the line.
                if (FenceClose().Match(line) is { Success: true } close && close.Groups[1].Value[0] == fence[0] && close.Groups[1].Length >= fence.Length)
                {
                    fence = "";
                }
                continue;
            }
            // A backtick fence's info string holds no backtick: ```code``` on one line is a code span.
            if (FenceOpen().Match(line) is { Success: true } open && !(open.Groups[1].Value[0] == '`' && open.Groups["info"].Value.Contains('`')))
            {
                fence = open.Groups[1].Value;
                continue;
            }
            lines[n] = Line(line);
        }
        return string.Join('\n', lines);
    }

    private static string Line(string s)
    {
        var sb = new StringBuilder(s.Length + 16);
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '\\' && i + 1 < s.Length)
            {
                sb.Append(c).Append(s[i + 1]);
                i += 2;
            }
            else if (c == '`')
            {
                i = CodeSpan(s, i, sb);
            }
            else if (c == '[')
            {
                i = Bracket(s, i, sb);
            }
            else if (c == '<')
            {
                i = Autolink(s, i, sb);
            }
            else if (Boundary(s, i) && Match(s, i, out var end, out var link))
            {
                sb.Append(link.Markdown);
                i = end;
            }
            else if (Boundary(s, i) && DrivePathWithSpaces().Match(s, i) is { Success: true } spaced)
            {
                sb.Append(spaced.Value);
                i += spaced.Length;
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }
        return sb.ToString();
    }

    // A reference starts at a word's edge: not inside a word, a path, a fragment or a URL (owner/repo#n is not read out of one).
    private static bool Boundary(string s, int i) =>
        i == 0 || !(char.IsLetterOrDigit(s[i - 1]) || s[i - 1] is '/' or '.' or '-' or '_' or '#' or '@' or '%' or '=' or '~' or '&');

    private readonly record struct Found(string Target, string Label, bool Away)
    {
        public string Markdown => $"[{Label}{(Away ? Followable.Away : "")}]({Target})";
    }

    // The reference at s[i], reading to its end: a pilot:// link, a web address (a GitHub PR among them) or owner/repo#n.
    private static bool Match(string s, int i, out int end, out Found found)
    {
        end = i;
        found = default;
        var rest = s.AsSpan(i);
        if (rest.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || rest.StartsWith(PilotLink.Scheme + "://", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
        {
            var length = TokenLength(s, i);
            var token = s.Substring(i, length);
            if (length <= token.IndexOf("//", StringComparison.Ordinal) + 2)
            {
                return false;
            }
            // A parenthesis in a web address would end the link's target early: written as %28 and %29 there. Any other address with one is left as words.
            var hasParen = token.AsSpan().ContainsAny('(', ')');
            if (hasParen && !(token.StartsWith("http", StringComparison.OrdinalIgnoreCase) && PrRef.Parse(token) is null))
            {
                return false;
            }
            if (hasParen)
            {
                if (!Uri.TryCreate(token, UriKind.Absolute, out var wiki) || wiki.Host.Length == 0)
                {
                    return false;
                }
                found = new Found(token.Replace("(", "%28").Replace(")", "%29"), Escape(token), true);
                end = i + length;
                return true;
            }
            if (token.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                if (!FileRef.TryFromUrl(token, out var fileNamed))
                {
                    return false;
                }
                found = new Found(token, Escape(fileNamed.Words), true);
            }
            else if (token.StartsWith(PilotLink.Scheme, StringComparison.OrdinalIgnoreCase))
            {
                if (!PilotLink.TryParse(token, out var pilot))
                {
                    return false;
                }
                found = new Found(token, Escape(PilotWords(pilot)), false);
            }
            else if (PrRef.Parse(token) is { } pr)
            {
                // The address's own fragment (a comment on the PR) stays the target, so the click lands where the address points.
                found = new Found(token.Contains('#') ? token : PullRequestLinks.Url(pr), Escape(pr.ToString()), true);
            }
            else if (Uri.TryCreate(token, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
            {
                found = new Found(token, Escape(token), true);
            }
            else
            {
                return false;
            }
            end = i + length;
            return true;
        }
        if (OwnerRepoNumber().Match(s, i) is { Success: true } m && PrRef.Parse(m.Value) is { } named && !NamesAFile(m.Groups[2].Value))
        {
            found = new Found(PullRequestLinks.Url(named), Escape(named.ToString()), true);
            end = i + m.Length;
            return true;
        }
        // A file by its shape alone: no disk read here, the click finds out whether it is there (PIL1860).
        if (FileRef.TryRead(s, i, out var file, out var taken))
        {
            found = new Found(file.Url, Escape(s.Substring(i, taken)), true);
            end = i + taken;
            return true;
        }
        return false;
    }

    // src/Foo.cs#12 is a file and a line, not PR 12 of a repository called Foo.cs.
    private static bool NamesAFile(string repo) => repo.LastIndexOf('.') is var dot and > 0 && FileExtensions.Contains(repo[(dot + 1)..]);

    // What a pilot: link reads as: its card's id, its flight's code (and leg), its session's id.
    private static string PilotWords(PilotLink link) => link.Kind switch
    {
        PilotLinkKind.Flight => link.Leg is { } leg ? $"{link.FlightCode}/{leg}" : link.FlightCode ?? "flight",
        PilotLinkKind.Session => link.SessionId ?? "session",
        _ => link.CardId ?? "cards",
    };

    // A bare address runs to white space or an angle bracket or a backtick, less the punctuation that ends the sentence around it.
    private static int TokenLength(string s, int start)
    {
        var end = start;
        while (end < s.Length && !char.IsWhiteSpace(s[end]) && s[end] is not ('<' or '>' or '`'))
        {
            end++;
        }
        while (end > start)
        {
            var last = s[end - 1];
            var token = s.AsSpan(start, end - start);
            if (last is '.' or ',' or ';' or ':' or '!' or '?' or '*' or '_' or '~' or '\'' or '"'
                || last == ')' && token.Count('(') < token.Count(')')
                || last == ']' && token.Count('[') < token.Count(']'))
            {
                end--;
                continue;
            }
            break;
        }
        return end - start;
    }

    // The words of a link, kept as they are in Markdown: its own marks are escaped.
    private static string Escape(string words)
    {
        var sb = new StringBuilder(words.Length + 4);
        foreach (var c in words)
        {
            if (c is '\\' or '*' or '_' or '[' or ']' or '`')
            {
                sb.Append('\\');
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    // A code span (a run of backticks to the next run of the same length): left alone, or, when it holds exactly one reference, the link's words.
    private static int CodeSpan(string s, int i, StringBuilder sb)
    {
        var ticks = 0;
        while (i + ticks < s.Length && s[i + ticks] == '`')
        {
            ticks++;
        }
        var close = CloseOfSpan(s, i + ticks, ticks);
        if (close < 0)
        {
            sb.Append('`', ticks);
            return i + ticks;
        }
        var span = s.Substring(i, close + ticks - i);
        var content = s.Substring(i + ticks, close - i - ticks).Trim();
        if (content.Length > 0 && Match(content, 0, out var end, out var found) && end == content.Length)
        {
            sb.Append('[').Append(span).Append(found.Away ? Followable.Away : "").Append("](").Append(found.Target).Append(')');
        }
        else
        {
            sb.Append(span);
        }
        return close + ticks;
    }

    // The index of the next run of exactly <paramref name="ticks"/> backticks at or after <paramref name="from"/>, or -1.
    private static int CloseOfSpan(string s, int from, int ticks)
    {
        var j = from;
        while (j < s.Length)
        {
            if (s[j] != '`')
            {
                j++;
                continue;
            }
            var run = 0;
            while (j + run < s.Length && s[j + run] == '`')
            {
                run++;
            }
            if (run == ticks)
            {
                return j;
            }
            j += run;
        }
        return -1;
    }

    // <https://...> as the Markdown writes an autolink: a reference inside it becomes the link; anything else is copied whole.
    private static int Autolink(string s, int i, StringBuilder sb)
    {
        var close = s.IndexOf('>', i + 1);
        if (close > i + 1 && !s.AsSpan(i + 1, close - i - 1).ContainsAny(' ', '\t', '<'))
        {
            var inner = s.Substring(i + 1, close - i - 1);
            if (Match(inner, 0, out var end, out var found) && end == inner.Length)
            {
                sb.Append(found.Markdown);
            }
            else
            {
                sb.Append(s, i, close + 1 - i);
            }
            return close + 1;
        }
        sb.Append('<');
        return i + 1;
    }

    // A bracket: the start of an inline link (its words and target are kept, a web target given the away mark), an image or a reference link
    // (copied whole), or plain text, where what is inside is read on.
    private static int Bracket(string s, int i, StringBuilder sb)
    {
        var image = sb.Length > 0 && sb[^1] == '!';
        var close = CloseOfBracket(s, i);
        if (close < 0)
        {
            sb.Append('[');
            return i + 1;
        }
        if (close + 1 < s.Length && s[close + 1] == ':' && s.AsSpan(0, i).Trim().Length == 0)
        {
            // A reference definition: the whole line is as it was written.
            sb.Append(s, i, s.Length - i);
            return s.Length;
        }
        if (close + 1 < s.Length && s[close + 1] == '[')
        {
            var label = CloseOfBracket(s, close + 1);
            if (label > 0)
            {
                sb.Append(s, i, label + 1 - i);
                return label + 1;
            }
        }
        if (close + 1 < s.Length && s[close + 1] == '(' && CloseOfParen(s, close + 1) is var paren and > 0)
        {
            var words = s.Substring(i + 1, close - i - 1);
            var destination = s.Substring(close + 2, paren - close - 2);
            // A target that is a plain path ([Foo.cs](src/Foo.cs:12)) is a file link: its target becomes the file: URL the click reads.
            if (!image && Target(destination) is { Length: > 0 } plain && !IsWeb(plain) && !IsFile(plain) && !plain.Contains("://")
                && FileRef.TryRead(plain, 0, out var plainFile, out var plainLength) && plainLength == plain.Length)
            {
                destination = plainFile.Url;
            }
            if (!image && (IsWeb(Target(destination)) || IsFile(Target(destination))) && !words.TrimEnd().EndsWith(Followable.Away.Trim(), StringComparison.Ordinal))
            {
                sb.Append('[').Append(words).Append(Followable.Away).Append("](").Append(destination).Append(')');
            }
            else
            {
                sb.Append(s, i, paren + 1 - i);
            }
            return paren + 1;
        }
        sb.Append('[');
        return i + 1;
    }

    private static string Target(string destination)
    {
        var d = destination.Trim();
        if (d.StartsWith('<') && d.IndexOf('>') is var gt and > 0)
        {
            return d[1..gt];
        }
        var space = d.IndexOfAny([' ', '\t']);
        return space < 0 ? d : d[..space];
    }

    // A file: link the chat can open (no host, no query); any other is left as written and opens nothing.
    private static bool IsFile(string target) => FileRef.TryFromUrl(target, out _);

    private static bool IsWeb(string target) =>
        Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    // The ] that closes the [ at <paramref name="open"/>: escapes and code spans inside are skipped, a nested [ is matched. -1 when none.
    private static int CloseOfBracket(string s, int open)
    {
        var depth = 0;
        for (var j = open; j < s.Length; j++)
        {
            switch (s[j])
            {
                case '\\':
                    j++;
                    break;
                case '`':
                    var ticks = 1;
                    while (j + ticks < s.Length && s[j + ticks] == '`')
                    {
                        ticks++;
                    }
                    var close = CloseOfSpan(s, j + ticks, ticks);
                    j = close < 0 ? j + ticks - 1 : close + ticks - 1;
                    break;
                case '[':
                    depth++;
                    break;
                case ']':
                    if (--depth == 0)
                    {
                        return j;
                    }
                    break;
            }
        }
        return -1;
    }

    // The ) that closes the ( at <paramref name="open"/>, parentheses inside matched. -1 when none.
    private static int CloseOfParen(string s, int open)
    {
        var depth = 0;
        for (var j = open; j < s.Length; j++)
        {
            switch (s[j])
            {
                case '\\':
                    j++;
                    break;
                case '(':
                    depth++;
                    break;
                case ')':
                    if (--depth == 0)
                    {
                        return j;
                    }
                    break;
            }
        }
        return -1;
    }
}
