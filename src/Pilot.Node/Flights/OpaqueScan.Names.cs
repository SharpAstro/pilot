namespace Pilot.Node;

/// <summary>
/// Whether a word of a script names a file. A word may be a pattern (<c>*.sh</c>, <c>f[!x]sh</c>) or a list (<c>{f,g}.sh</c>), read here by hand:
/// a script may hold any text, <c>$files[$i-1]</c> or a lone <c>[</c> too, and none may fail the scan. What the shells read differently, or what
/// is not read here, counts as a match.
/// </summary>
public static partial class OpaqueScan
{
    // No file's path is longer, so what is longer is text, and names a file only by its very name.
    private const int MaxPattern = 4096;

    // More words than this from one list count as any.
    private const int MaxListed = 64;

    private static string BaseName(string path) => path[(path.TrimEnd('/').LastIndexOf('/') + 1)..].TrimEnd('/');

    // The name a path ends in as Windows takes it, which drops the dots and blanks at its end.
    private static string LastName(string path) => BaseName(path).TrimEnd('.', ' ');

    // A word made ready to be compared with files, and a file with words. What depends on one side alone (the name it ends in, the words a list
    // stands for) is worked out once, since a script may have thousands of words to compare with hundreds of files.
    private readonly record struct Worded(string Text, string Last, string[] Patterns)
    {
        public static Worded Of(string word) => new(word, LastName(word),
            word.Length <= MaxPattern && word.AsSpan().IndexOfAny("*?[{") >= 0 ? [.. Listed(word).Select(LastName)] : []);
    }

    private readonly record struct Filed(string Path, string Name, string Last)
    {
        public static Filed Of(string path) => new(path, BaseName(path), LastName(path));
    }

    // Whether two files' paths end in one name, whatever folder either is in.
    private static bool SameFile(string path, string file) =>
        LastName(file) is { Length: > 0 } name && name.Equals(LastName(path), StringComparison.OrdinalIgnoreCase);

    // Whether a word a shell reads ends in the file's name, whatever folder either is in, or in a pattern or a list the name fits.
    private static bool SameName(string word, string file) => SameName(Worded.Of(word), Filed.Of(file));

    private static bool SameName(in Worded word, in Filed file) =>
        file.Last.Length > 0 && file.Last.Equals(word.Last, StringComparison.OrdinalIgnoreCase) || Fits(word, file);

    // Whether the word is a pattern or a list that the file's name fits.
    private static bool Fits(string word, string file) => Fits(Worded.Of(word), Filed.Of(file));

    private static bool Fits(in Worded word, in Filed file)
    {
        if (file.Last.Length > 0)
        {
            foreach (var pattern in word.Patterns)
            {
                if (Matches(pattern, file.Last))
                {
                    return true;
                }
            }
        }
        return false;
    }

    // Whether a word names the file: by its name, inside a longer word, or by a pattern.
    private static bool Names(string mention, string path) => Names(Worded.Of(mention), Filed.Of(path));

    private static bool Names(in Worded mention, in Filed file)
    {
        var (name, text) = (file.Name, mention.Text);
        if (name.Length == 0 || text.Length == 0)
        {
            return false;
        }
        if (SameName(mention, file))
        {
            return true;
        }
        static bool Part(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-';
        for (var at = text.IndexOf(name, StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(name, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            if ((at == 0 || !Part(text[at - 1])) && (at + name.Length == text.Length || !Part(text[at + name.Length])))
            {
                return true;
            }
        }
        return false;
    }

    // The words bash makes of one: a{b,c} is ab and ac. A range ({1..9}), and more words than MaxListed, stand as a *.
    private static List<string> Listed(string word)
    {
        var made = new List<string>();
        var left = new Stack<string>([word]);
        while (left.TryPop(out var one))
        {
            if (Braces(one) is not { } list)
            {
                made.Add(one);
                continue;
            }
            foreach (var part in made.Count + left.Count + list.Parts.Count > MaxListed ? ["*"] : list.Parts)
            {
                left.Push(one[..list.Open] + part + one[(list.Close + 1)..]);
            }
        }
        return made;
    }

    // A { ... } of the word that is a list with no other inside, and what stands between its commas; null when there is none.
    private static (int Open, int Close, List<string> Parts)? Braces(string word)
    {
        var opened = new Stack<(int At, List<int> Commas)>();
        for (var at = 0; at < word.Length; at++)
        {
            if (word[at] == '{')
            {
                opened.Push((at, []));
            }
            else if (word[at] == ',' && opened.TryPeek(out var around))
            {
                around.Commas.Add(at);
            }
            else if (word[at] == '}' && opened.TryPop(out var closed))
            {
                if (closed.Commas.Count > 0)
                {
                    int[] ends = [closed.At, .. closed.Commas, at];
                    return (closed.At, at, [.. ends.Zip(ends.Skip(1), (from, to) => word[(from + 1)..to])]);
                }
                if (word.AsSpan(closed.At, at - closed.At).IndexOf("..") >= 0)
                {
                    return (closed.At, at, ["*"]);
                }
            }
        }
        return null;
    }

    // Whether the name fits the pattern: * is any run of characters, ? any one, [...] one of those in it.
    private static bool Matches(string pattern, string name)
    {
        var (at, next, star, from) = (0, 0, -1, 0);
        while (next < name.Length)
        {
            if (at < pattern.Length && pattern[at] == '*')
            {
                (star, from) = (at++, next);
            }
            else if (at < pattern.Length && FitsOne(pattern, at, name[next]) is { } after)
            {
                (at, next) = (after, next + 1);
            }
            else if (star >= 0)
            {
                // The last * takes one character more.
                (at, next) = (star + 1, ++from);
            }
            else
            {
                return false;
            }
        }
        return pattern.AsSpan(at).TrimStart('*').IsEmpty;
    }

    // Where the pattern goes on after what stands at <at> took the character; null when it does not take it.
    private static int? FitsOne(string pattern, int at, char c)
    {
        static bool Same(char a, char b) => char.ToUpperInvariant(a) == char.ToUpperInvariant(b);
        if (pattern[at] != '[' || Closing(pattern, at) is not { } close)
        {
            // A [ that nothing closes is the character.
            return pattern[at] == '?' || Same(pattern[at], c) ? at + 1 : null;
        }
        var set = pattern.AsSpan(at + 1, close - at - 1);
        // bash reads [!x] as every character but x, PowerShell as ! or x, and a class ([:alpha:]) only bash reads: any character fits these.
        if (set[0] is '!' or '^' || set.IndexOf("[:") >= 0 || set.IndexOf("[.") >= 0 || set.IndexOf("[=") >= 0)
        {
            return close + 1;
        }
        for (var i = 0; i < set.Length; i++)
        {
            var (low, high) = (set[i], set[i]);
            if (i + 2 < set.Length && set[i + 1] == '-')
            {
                // No shell takes a range from high to low; read as the same range, it is a match where in doubt.
                (low, high) = set[i] <= set[i + 2] ? (set[i], set[i + 2]) : (set[i + 2], set[i]);
                i += 2;
            }
            if (char.ToLowerInvariant(c) is var lower && lower >= low && lower <= high || char.ToUpperInvariant(c) is var upper && upper >= low && upper <= high)
            {
                return close + 1;
            }
        }
        return null;
    }

    // The ] that closes the [ at <open>. One that stands first in it is a character of it, and so is one inside a class.
    private static int? Closing(string pattern, int open)
    {
        var at = open + 1;
        at += at < pattern.Length && pattern[at] is '!' or '^' ? 1 : 0;
        at += at < pattern.Length && pattern[at] == ']' ? 1 : 0;
        for (; at < pattern.Length; at++)
        {
            if (pattern[at] == ']')
            {
                return at;
            }
            if (pattern[at] == '[' && at + 1 < pattern.Length && pattern[at + 1] is ':' or '.' or '='
                && pattern.IndexOf($"{pattern[at + 1]}]", at + 2, StringComparison.Ordinal) is var end and >= 0)
            {
                at = end + 1;
            }
        }
        return null;
    }
}
