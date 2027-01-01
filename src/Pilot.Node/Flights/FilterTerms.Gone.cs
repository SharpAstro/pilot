using System.Text;
using System.Text.RegularExpressions;

namespace Pilot.Node.Flights;

/// <summary>
/// The name terms whose tests the base has removed since the check was planned (pilot #2288): read from source texts as they were, and taken
/// out of a check's filter or replaced by the classes their tests moved to. Pure: what removed them is the node's to find.
/// </summary>
public static partial class FilterTerms
{
    /// <summary>The tests the source texts declare, as <see cref="Load"/> reads them from folders; for the texts a commit changed.</summary>
    internal static Project FromTexts(string name, IEnumerable<(string Path, string Text)> files)
    {
        var project = new Project { Name = name };
        foreach (var (path, text) in files)
        {
            var types = new List<TypeInfo>();
            Declare(text, path, types);
            project.Add(new SourceFile(path, SlowTrait().IsMatch(text), InvariantTrait().IsMatch(text)));
            project.Types.AddRange(types);
        }
        Index(project);
        return project;
    }

    /// <summary>
    /// <paramref name="project"/> as it was: each file of <paramref name="then"/> (by full path) with the text it had, or without the file when it was not
    /// there (a null text). The whole project, so a class reads with the tests it inherits from a file nothing changed.
    /// </summary>
    internal static Project AsItWas(Project project, IReadOnlyCollection<(string Path, string? Text)> then)
    {
        var was = FromTexts(project.Name, then.Where(f => f.Text is not null).Select(f => (f.Path, f.Text ?? "")));
        var replaced = new HashSet<string>(then.Select(f => Path.GetFullPath(f.Path)), StringComparer.OrdinalIgnoreCase);
        was.Types.AddRange(project.Types.Where(t => !replaced.Contains(Path.GetFullPath(t.File))));
        return was;
    }

    /// <summary>
    /// The files a <c>git diff</c> written with its whole files as context changes, each with its text on the old side (null for one added since).
    /// Null when a path is quoted, which none of a project's sources is.
    /// </summary>
    internal static List<(string Path, string? Text)>? OldSides(string diff)
    {
        var files = new List<(string, string?)>();
        var text = new StringBuilder();
        string? path = null;
        var (added, inHunk) = (false, false);
        void Close()
        {
            if (path is not null)
            {
                files.Add((path, added ? null : text.ToString()));
            }
            text.Clear();
            (path, added, inHunk) = (null, false, false);
        }
        foreach (var range in diff.AsSpan().Split('\n'))
        {
            var line = diff.AsSpan()[range];
            if (line.StartsWith("diff --git "))
            {
                Close();
            }
            else if (line.StartsWith("@@"))
            {
                inHunk = true;
            }
            else if (inHunk)
            {
                if (line.Length > 0 && line[0] is ' ' or '-')
                {
                    text.Append(line[1..]).Append('\n');
                }
            }
            else if (line.StartsWith("--- ") || line.StartsWith("+++ "))
            {
                // A name with a space in it is followed by a tab.
                var name = line[4..].TrimEnd('\t');
                if (name.StartsWith("\""))
                {
                    return null;
                }
                if (name is "/dev/null")
                {
                    added |= line[0] == '-';
                }
                else
                {
                    path = name[2..].ToString();
                }
            }
        }
        Close();
        return files;
    }

    /// <summary>The last identifier a term's value names (the class of <c>Ns.Class.</c>, the method of <c>Ns.Class.Method(...)</c>); null when it names none.</summary>
    internal static string? LastName(Term term)
    {
        var value = term.Value;
        var paren = value.IndexOf('(');
        var names = Identifier().Matches(paren > 0 ? value[..paren] : value);
        return names.Count == 0 ? null : names[^1].Value;
    }

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex Identifier();

    /// <summary>The names of the test methods <paramref name="term"/> matches in <paramref name="project"/>.</summary>
    internal static HashSet<string> MethodsMatched(Term term, Project project)
    {
        var byName = project.Types.ToLookup(t => t.Simple, StringComparer.Ordinal);
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in project.Types.Where(t => !t.Abstract))
        {
            foreach (var method in Inherited(type, byName, []))
            {
                var matched = term.Property switch
                {
                    "classname" or TestFilters.Class => Forms(type).Any(f => Fits(term, f)),
                    "name" => Fits(term, method) || Forms(type).Any(f => Fits(term, $"{f}.{method}")),
                    _ => Forms(type).Any(f => Fits(term, $"{f}.{method}")),
                };
                if (matched)
                {
                    found.Add(method);
                }
            }
        }
        return found;
    }

    /// <summary>The test classes of <paramref name="project"/> by full name (<c>Ns.Outer+Inner</c>) that hold one of <paramref name="methods"/>, each with those it holds.</summary>
    internal static Dictionary<string, HashSet<string>> Holding(Project project, IReadOnlySet<string> methods)
    {
        var byName = project.Types.ToLookup(t => t.Simple, StringComparer.Ordinal);
        var holding = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var type in project.Types.Where(t => !t.Abstract))
        {
            var held = Inherited(type, byName, []).Where(methods.Contains).ToList();
            if (held.Count == 0)
            {
                continue;
            }
            // The parts of a partial class are one class.
            if (!holding.TryGetValue(Forms(type)[0], out var all))
            {
                holding[Forms(type)[0]] = all = new HashSet<string>(StringComparer.Ordinal);
            }
            all.UnionWith(held);
        }
        return holding;
    }

    /// <summary>The classes that hold one of <paramref name="methods"/> in <paramref name="after"/> and did not in <paramref name="before"/>, each with those it gained.</summary>
    internal static Dictionary<string, HashSet<string>> Gained(Project before, Project after, IReadOnlySet<string> methods)
    {
        var had = Holding(before, methods);
        var gained = Holding(after, methods);
        foreach (var (name, held) in gained)
        {
            if (had.TryGetValue(name, out var already))
            {
                held.ExceptWith(already);
            }
        }
        return gained.Where(g => g.Value.Count > 0).ToDictionary(StringComparer.Ordinal);
    }

    // ---- taking terms out of a check ----

    /// <summary>What became of one <c>dotnet test</c> segment: its new text, the terms that were replaced or dropped, and whether no name term is left.</summary>
    internal sealed record Rewritten(string Segment, List<string> Changed, bool NoneLeft);

    /// <summary>
    /// <paramref name="segment"/> with each term of <paramref name="gone"/> (by <see cref="Term.Text"/>) replaced by the classes listed for it, or
    /// dropped when none are. A term in an <c>&amp;</c> group takes the group with it. A segment left with no name term runs the project's
    /// invariant tests, or, with none (<paramref name="invariant"/> false), builds it. What cannot be rewritten safely is returned as it was.
    /// </summary>
    internal static Rewritten Without(string segment, IReadOnlyDictionary<string, List<string>> gone, bool invariant)
    {
        var unchanged = new Rewritten(segment, [], false);
        var tokens = CheckPaths.Tokenize(segment);
        var start = tokens.Count > 0 && tokens[0].Value == "&" ? 1 : 0;
        if (tokens.Count < start + 2)
        {
            return unchanged;
        }
        var at = new int[tokens.Count];
        var cursor = 0;
        for (var i = 0; i < tokens.Count; i++)
        {
            var found = segment.IndexOf(tokens[i].Raw, cursor, StringComparison.Ordinal);
            if (found < 0)
            {
                return unchanged;
            }
            at[i] = found;
            cursor = found + tokens[i].Raw.Length;
        }
        var end = start + 2;
        while (end < tokens.Count && tokens[end].Value != "--")
        {
            end++;
        }
        var platform = TestFilters.Read(tokens.Take(end).Skip(start + 2).Select(t => t.Value)).Any(f => TestFilters.IsPlatform(f.Option));
        var words = tokens.Select(t => t.Value).ToList();
        var edits = new List<(int From, int To, string Text)>();
        var changed = new List<string>();
        var noneLeft = false;

        if (!platform)
        {
            for (var i = start + 2; i < end; i++)
            {
                if (!TestFilters.IsVsTest(words[i]))
                {
                    continue;
                }
                var equals = words[i].IndexOf('=');
                var index = equals < 0 ? i + 1 : i;
                if (index >= end)
                {
                    return unchanged;
                }
                var expression = equals < 0 ? words[index] : words[i][(equals + 1)..];
                var prefix = equals < 0 ? "" : TestFilters.VsTest + "=";
                if (expression.Contains('\'') || Parse(expression) is not { } tree)
                {
                    return unchanged;
                }
                var seen = new List<string>();
                var left = Transform(tree, gone, seen);
                if (seen.Count == 0)
                {
                    return unchanged;
                }
                changed.AddRange(Expression(expression).Select(t => t.Text).Where(gone.ContainsKey).Distinct(StringComparer.Ordinal));
                if (left is null || !HasName(left))
                {
                    noneLeft = true;
                }
                else
                {
                    edits.Add((at[index], at[index] + tokens[index].Raw.Length, $"{prefix}'{Write(left)}'"));
                }
                break;
            }
        }
        else
        {
            noneLeft = PlatformEdits(words, tokens, at, start, end, gone, edits, changed);
        }

        if (noneLeft)
        {
            var left = invariant
                ? TestFilters.Append(TestFilters.Remove(segment, includeVsTest: true), platform ? $"{TestFilters.Trait} Category={InvariantChecks.Category}" : $"{TestFilters.VsTest} Category={InvariantChecks.Category}")
                : Build(segment, tokens, at, start, end);
            return new Rewritten(left, changed, true);
        }
        var result = segment;
        foreach (var (from, to, text) in edits.OrderByDescending(e => e.From))
        {
            var begin = from;
            while (text.Length == 0 && begin > 0 && result[begin - 1] == ' ')
            {
                begin--;
            }
            result = string.Concat(result.AsSpan(0, begin), text, result.AsSpan(to));
        }
        return result == segment ? unchanged : new Rewritten(result, changed, false);
    }

    // The edits to a Platform segment's class and method values: one goes only when another value of the same option stays (its kinds are ANDed).
    // True when no class or method value is left at all, so the segment names nothing.
    private static bool PlatformEdits(List<string> words, List<CheckPaths.Token> tokens, int[] at, int start, int end,
        IReadOnlyDictionary<string, List<string>> gone, List<(int From, int To, string Text)> edits, List<string> changed)
    {
        // Each occurrence of a class or method option: its word, and its values as (word index, value).
        var occurrences = new List<(int Option, string Name, List<(int Index, string Value)> Values)>();
        for (var i = start + 2; i < end; i++)
        {
            var name = TestFilters.NameOf(words[i]).ToLowerInvariant();
            if (name is not (TestFilters.Class or TestFilters.Method))
            {
                continue;
            }
            var equals = words[i].IndexOf('=');
            if (equals > 0)
            {
                occurrences.Add((i, name, [(i, words[i][(equals + 1)..])]));
                continue;
            }
            var take = TestFilters.ValueCount(words, i);
            occurrences.Add((i, name, [.. Enumerable.Range(i + 1, take).Select(k => (k, words[k]))]));
            i += take;
        }
        var lists = (string name, string value) => gone.TryGetValue($"{name} {value}", out var classes) ? classes : null;
        var staying = occurrences.SelectMany(o => o.Values.Select(v => (o.Name, Classes: lists(o.Name, v.Value))))
            .Where(x => x.Classes is not { Count: 0 }).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        if (staying.Count == 0)
        {
            changed.AddRange(occurrences.SelectMany(o => o.Values.Select(v => $"{o.Name} {v.Value}")).Where(gone.ContainsKey).Distinct(StringComparer.Ordinal));
            return changed.Count > 0;
        }
        foreach (var (option, name, values) in occurrences)
        {
            var dropped = new List<int>();
            foreach (var (index, value) in values)
            {
                if (lists(name, value) is not { } classes || (classes.Count == 0 && !staying.Contains(name)))
                {
                    continue;
                }
                changed.Add($"{name} {value}");
                if (classes.Count == 0)
                {
                    dropped.Add(index);
                    continue;
                }
                var written = string.Join(' ', classes.Select(c => name == TestFilters.Method ? c + ".*" : c));
                edits.Add((at[index], at[index] + tokens[index].Raw.Length, index == option ? $"{name} {written}" : written));
            }
            if (dropped.Count == 0)
            {
                continue;
            }
            // Every value of this occurrence gone: the option word goes with them (another occurrence keeps the option).
            if (dropped.Count == values.Count)
            {
                edits.Add((at[option], at[values[^1].Index] + tokens[values[^1].Index].Raw.Length, ""));
                continue;
            }
            edits.AddRange(dropped.Select(i => (at[i], at[i] + tokens[i].Raw.Length, "")));
        }
        return false;
    }

    // dotnet build of the segment's projects, keeping its configuration and properties.
    private static string Build(string segment, List<CheckPaths.Token> tokens, int[] at, int start, int end)
    {
        var paths = CheckPaths.PathsOf(tokens);
        var kept = new List<string> { tokens[start].Raw, "build" };
        for (var i = start + 2; i < end; i++)
        {
            var value = tokens[i].Value;
            if (value is "-c" or "--configuration" && i + 1 < end)
            {
                kept.Add(tokens[i].Raw);
                kept.Add(tokens[++i].Raw);
            }
            else if (value.StartsWith("-p:", StringComparison.Ordinal) || value.StartsWith("--property:", StringComparison.Ordinal)
                || value.StartsWith("--configuration=", StringComparison.Ordinal) || value.StartsWith("-c=", StringComparison.Ordinal))
            {
                kept.Add(tokens[i].Raw);
            }
        }
        foreach (var path in paths)
        {
            kept.Insert(2, path.Contains(' ') ? $"'{path}'" : path);
        }
        var from = at[0];
        var to = at[end - 1] + tokens[end - 1].Raw.Length;
        return string.Concat(segment.AsSpan(0, from), (start == 1 ? "& " : "") + string.Join(' ', kept), segment.AsSpan(to));
    }

    // ---- a VSTest expression as a tree ----

    private abstract record Node;

    private sealed record Leaf(string Text) : Node;

    private sealed record Group(Node Inner) : Node;

    private sealed record Or(List<Node> Parts) : Node;

    private sealed record And(List<Node> Parts) : Node;

    // & binds tighter than |, as VSTest reads it. Null for an expression that is not well formed.
    private static Node? Parse(string expression)
    {
        var at = 0;
        var node = ParseOr(expression, ref at);
        return at == expression.Length ? node : null;
    }

    private static Node? ParseOr(string s, ref int at) => ParseJoined(s, ref at, '|', ParseAnd, parts => new Or(parts));

    private static Node? ParseAnd(string s, ref int at) => ParseJoined(s, ref at, '&', ParseAtom, parts => new And(parts));

    private delegate Node? Reader(string s, ref int at);

    private static Node? ParseJoined(string s, ref int at, char join, Reader next, Func<List<Node>, Node> make)
    {
        var parts = new List<Node>();
        while (true)
        {
            if (next(s, ref at) is not { } part)
            {
                return null;
            }
            parts.Add(part);
            if (at >= s.Length || s[at] != join)
            {
                return parts.Count == 1 ? parts[0] : make(parts);
            }
            at++;
        }
    }

    private static Node? ParseAtom(string s, ref int at)
    {
        while (at < s.Length && char.IsWhiteSpace(s[at]))
        {
            at++;
        }
        if (at < s.Length && s[at] == '(')
        {
            at++;
            if (ParseOr(s, ref at) is not { } inner || at >= s.Length || s[at] != ')')
            {
                return null;
            }
            at++;
            while (at < s.Length && char.IsWhiteSpace(s[at]))
            {
                at++;
            }
            return new Group(inner);
        }
        var text = new StringBuilder();
        while (at < s.Length && s[at] is not ('|' or '&' or '(' or ')'))
        {
            if (s[at] == '\\' && at + 1 < s.Length)
            {
                text.Append(s[at++]);
            }
            text.Append(s[at++]);
        }
        var leaf = text.ToString().Trim();
        return leaf.Length == 0 ? null : new Leaf(leaf);
    }

    // Null when the node is gone. seen collects the terms that were replaced or dropped.
    private static Node? Transform(Node node, IReadOnlyDictionary<string, List<string>> gone, List<string> seen)
    {
        switch (node)
        {
            case Leaf leaf:
                if (Expression(leaf.Text) is not [var term] || !gone.TryGetValue(term.Text, out var classes))
                {
                    return leaf;
                }
                seen.Add(term.Text);
                List<Node> written = [.. classes.Select(c => new Leaf($"FullyQualifiedName~{c}."))];
                return written.Count switch { 0 => null, 1 => written[0], _ => new Group(new Or(written)) };
            case Group group:
                return Transform(group.Inner, gone, seen) is { } inner ? new Group(inner) : null;
            case Or or:
                List<Node> kept = [.. or.Parts.Select(p => Transform(p, gone, seen)).OfType<Node>()];
                return kept.Count switch { 0 => null, 1 => kept[0], _ => new Or(kept) };
            case And and:
                List<Node> all = [.. and.Parts.Select(p => Transform(p, gone, seen)).OfType<Node>()];
                return all.Count == and.Parts.Count ? new And(all) : null;
            default:
                return node;
        }
    }

    private static bool HasName(Node node) => node switch
    {
        Leaf leaf => Expression(leaf.Text).Count > 0,
        Group group => HasName(group.Inner),
        Or or => or.Parts.Any(HasName),
        And and => and.Parts.Any(HasName),
        _ => false,
    };

    private static string Write(Node node) => node switch
    {
        Leaf leaf => leaf.Text,
        Group group => $"({Write(group.Inner)})",
        Or or => string.Join('|', or.Parts.Select(Write)),
        And and => string.Join('&', and.Parts.Select(Write)),
        _ => "",
    };
}
