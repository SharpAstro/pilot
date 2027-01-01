using System.Text.RegularExpressions;

namespace Pilot.Node.Flights;

/// <summary>
/// A leg's check, widened to run the repo's invariant tests too. A leg's check is usually a narrow filter
/// (<c>--filter FullyQualifiedName~Foo</c>), and the repo-wide guards (the card catalog, the file-size limit, the fixtures
/// checked against real transcripts) are tagged <c>Category=Invariant</c> so one filter runs them all in seconds. No leg filter
/// named them, so PIL700, PIL715 and PIL697 (flights) went green in the plane and red in CI after the push. The node now widens
/// each filtered <c>dotnet test</c> when the leg is planned and again when it reruns the check, so such a break fails the leg.
/// </summary>
public static class InvariantChecks
{
    /// <summary>The trait value the guard tests carry (<c>[Trait("Category", "Invariant")]</c>).</summary>
    public const string Category = "Invariant";

    /// <summary>
    /// The check with each <c>dotnet test ... --filter &lt;expr&gt;</c> segment rewritten to <c>--filter '(&lt;expr&gt;)|Category=Invariant'</c>,
    /// single-quoted so pwsh and sh read it alike. A segment is left alone when it has no filter, when its filter already names the
    /// category (so widening twice changes nothing), or when the expression holds a single quote (no quoting both shells agree on).
    /// A Microsoft.Testing.Platform segment (<c>--filter-class</c> and the like) gets <c>--filter-trait Category=Invariant</c> added only
    /// when every filter it carries is a <c>--filter-trait</c>: xunit v3 ORs the filters of one kind and ANDs the kinds, so a trait added
    /// beside a class or method filter would narrow the run instead of widening it. Any other MTP segment is left unchanged.
    /// </summary>
    public static string With(string check) => Rewrite(check, _ => "Category=" + Category, platformTrait: true);

    /// <summary>
    /// The check with the tests a failed run named ORed into each VSTest <c>dotnet test</c> segment that names their project (pilot #1168: PIL1160's
    /// fix round left the one failing test, which its check did not run, and the next CI run failed on it again). A test's project is a dotted prefix of
    /// its name of two parts or more (<c>Pilot.Node.Tests</c> of <c>Pilot.Node.Tests.Foo.Bar</c>) standing in the segment as a word or a project file.
    /// A segment that names none of their projects, has no filter (it runs them all), or runs Microsoft.Testing.Platform is left alone.
    /// </summary>
    public static string WithTests(string check, IReadOnlyList<string> tests) => WithTests(check, tests, null).Check;

    /// <summary>
    /// <see cref="WithTests(string, IReadOnlyList{string})"/> placed by the plane's sources (pilot #1767): a test goes into a segment only when a
    /// test project that segment runs (<see cref="FilterTerms.Targets"/>, read by <see cref="FilterTerms.Load"/>) declares it, since a test's namespace
    /// need not name the project whose folder holds it (<c>PDF.Lib.Tests.X</c> lived in <c>PDF.Lib.Corpus.Tests</c>). A segment whose projects cannot be
    /// found or read, or declare no test, keeps the namespace rule. <c>LeftOut</c> names the tests no segment took, never put on another project's filter.
    /// A null plane is the plane-less form.
    /// </summary>
    public static (string Check, List<string> LeftOut) WithTests(string check, IReadOnlyList<string> tests, string? plane)
    {
        // A theory's arguments are no part of its FullyQualifiedName, and a name a filter cannot carry is left out.
        var names = tests.Select(t => t.IndexOf('(') is var paren and > 0 ? t[..paren] : t)
            .Where(t => t.Length > 0 && !t.Any(c => char.IsWhiteSpace(c) || c is '\'' or '"' or '|' or '&' or '!'))
            .Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0)
        {
            return (check, []);
        }
        var targets = plane is null ? [] : FilterTerms.Targets(check, plane);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var rewritten = Rewrite(check, segment =>
        {
            var named = PlacedBy(targets.FirstOrDefault(t => t.Segment == segment.Trim()), names, plane) ?? TestsOf(segment, names);
            taken.UnionWith(named);
            return named.Count > 0 ? string.Join('|', named.Select(t => "FullyQualifiedName~" + t)) : null;
        }, platformTrait: false);
        // A segment that takes a test but that Widen leaves as it was (a quoted or empty filter) does not run it: only a name the rewritten check holds is taken.
        return (rewritten, plane is null ? [] : [.. names.Where(n => !taken.Contains(n) || !rewritten.Contains("FullyQualifiedName~" + n, StringComparison.Ordinal))]);
    }

    // A test's term as WithTests writes it: a full name, so with a dot inside it, which a planned FullyQualifiedName~FooTests has not.
    internal const string TestTerm = @"FullyQualifiedName~[^|'()&!\s.]+\.[^|'()&!\s]*[^|'()&!\s.]";

    // What WithTests writes: a parenthesised group, then trailing |FullyQualifiedName~<test> terms, the whole filter single-quoted.
    private static readonly Regex Trailing = new($@"'(\(.*\))((?:\|{TestTerm})+)'", RegexOptions.Compiled);

    /// <summary>
    /// Repairs a stored check that already holds a failed test <see cref="WithTests(string, IReadOnlyList{string}, string?)"/> put on the wrong project's
    /// filter (pilot #1767, PDF333): a trailing <c>|FullyQualifiedName~&lt;test&gt;</c> outside the group of a VSTest segment is dropped when the segment's
    /// readable projects declare tests and none matches it (the test lives in another project, or the fix renamed or deleted it). The dropped tests are then
    /// placed by the plane-aware <see cref="WithTests(string, IReadOnlyList{string}, string?)"/>; <c>LeftOut</c> names those no segment took. A term inside the group, a
    /// Platform segment and a segment whose project cannot be read are never touched.
    /// </summary>
    public static (string Check, List<string> LeftOut) Repaired(string check, string plane)
    {
        var dropped = new List<string>();
        var result = check;
        var cursor = 0;
        foreach (var target in FilterTerms.Targets(check, plane))
        {
            var at = result.IndexOf(target.Segment, cursor, StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }
            cursor = at + target.Segment.Length;
            var match = Trailing.Match(target.Segment);
            if (!match.Success || FilterTerms.Load(target.Projects, plane) is not { FullNames.Count: > 0 } project)
            {
                continue;
            }
            var terms = match.Groups[2].Value.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(t => t["FullyQualifiedName~".Length..]).ToList();
            var gone = terms.Where(t => !FilterTerms.Matches(new FilterTerms.Term("FullyQualifiedName~" + t, "FullyQualifiedName", "~", t), project)).ToList();
            if (gone.Count == 0)
            {
                continue;
            }
            dropped.AddRange(gone);
            var kept = terms.Except(gone).Select(t => "|FullyQualifiedName~" + t);
            var segment = target.Segment[..match.Index] + "'" + match.Groups[1].Value + string.Concat(kept) + "'" + target.Segment[(match.Index + match.Length)..];
            result = string.Concat(result.AsSpan(0, at), segment, result.AsSpan(at + target.Segment.Length));
            cursor = at + segment.Length;
        }
        if (dropped.Count == 0)
        {
            return (check, []);
        }
        var (placed, leftOut) = WithTests(result, dropped, plane);
        return (placed, leftOut);
    }

    // The tests the segment's projects declare; null (the namespace rule) when they cannot be read or declare no test.
    private static List<string>? PlacedBy(FilterTerms.Target? target, List<string> names, string? plane)
    {
        if (target is null || plane is null || FilterTerms.Load(target.Projects, plane) is not { FullNames.Count: > 0 } project)
        {
            return null;
        }
        return [.. names.Where(n => FilterTerms.Matches(new FilterTerms.Term("FullyQualifiedName~" + n, "FullyQualifiedName", "~", n), project))];
    }

    /// <summary>
    /// The folder name of the project whose sources declare a test's class (the source file's nearest folder holding a project file), or null when none does.
    /// </summary>
    public static string? DefiningProject(string plane, string test) => DefiningProjects(plane, [test]).GetValueOrDefault(test);

    /// <summary>
    /// <see cref="DefiningProject"/> for many tests, reading each source file once (not once per test). A test no project defines has no entry.
    /// </summary>
    public static Dictionary<string, string> DefiningProjects(string plane, IReadOnlyCollection<string> tests)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        var wanted = new Dictionary<string, Regex>(StringComparer.Ordinal);
        foreach (var test in tests)
        {
            var parts = test.Split('.');
            if (parts.Length >= 2)
            {
                wanted[test] = new Regex($@"\b(?:class|record|struct)\s+{Regex.Escape(parts[^2])}\b");
            }
        }
        if (wanted.Count == 0 || !Directory.Exists(plane))
        {
            return found;
        }
        try
        {
            foreach (var file in Directory.EnumerateFiles(plane, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(plane, file).Replace('\\', '/');
                if (relative.Split('/').Any(d => d is "bin" or "obj" or ".git" or "node_modules"))
                {
                    continue;
                }
                var text = File.ReadAllText(file);
                var here = wanted.Where(w => !found.ContainsKey(w.Key) && w.Value.IsMatch(text)).Select(w => w.Key).ToList();
                if (here.Count == 0)
                {
                    continue;
                }
                for (var dir = Path.GetDirectoryName(file); dir is not null && dir.Length >= plane.Length; dir = Path.GetDirectoryName(dir))
                {
                    if (Directory.EnumerateFiles(dir, "*.csproj").Any())
                    {
                        foreach (var test in here)
                        {
                            found[test] = Path.GetFileName(dir);
                        }
                        break;
                    }
                }
                if (found.Count == wanted.Count)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return found;
    }

    /// <summary>
    /// The done report's line for failed tests left out of a check (#1767): each name followed by the project that defines it, when one does.
    /// </summary>
    public static string LeftOutLine(string plane, IReadOnlyCollection<string> tests)
    {
        var projects = DefiningProjects(plane, tests);
        return LeftOutPrefix + string.Join("; ", tests.Distinct(StringComparer.Ordinal).Select(t => projects.TryGetValue(t, out var p) ? $"{t} (in {p})" : t));
    }

    private const string LeftOutPrefix = "not run by the check, no test project it runs declares them: ";

    /// <summary>
    /// A rerun's left-out line merged into the one already on the leg, so a retried finish keeps the tests an earlier attempt left out.
    /// An entry is keyed by its test name; one in both keeps the newer.
    /// </summary>
    public static string MergeLeftOut(string? stored, string fresh)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith(LeftOutPrefix, StringComparison.Ordinal))
        {
            return fresh;
        }
        static IEnumerable<string> Entries(string line) => line[LeftOutPrefix.Length..].Split("; ", StringSplitOptions.RemoveEmptyEntries);
        static string Name(string entry) => entry.Split(' ')[0];
        var newer = Entries(fresh).ToList();
        var names = newer.Select(Name).ToHashSet(StringComparer.Ordinal);
        return LeftOutPrefix + string.Join("; ", Entries(stored).Where(e => !names.Contains(Name(e))).Concat(newer));
    }

    // A solution names every project in it; a project, its folder or its project file names that one.
    private static List<string> TestsOf(string segment, IReadOnlyList<string> tests) =>
        Regex.IsMatch(segment, @"\.slnx?(?=$|[\s'""])", RegexOptions.IgnoreCase) ? [.. tests] : [.. tests.Where(t => ProjectsOf(t).Any(p => Regex.IsMatch(segment, $@"(?<![\w.]){Regex.Escape(p)}(?=$|[\s/\\'""]|\.(?:cs|fs|vb)proj\b)", RegexOptions.IgnoreCase)))];

    private static IEnumerable<string> ProjectsOf(string test)
    {
        var parts = test.Split('.');
        for (var i = 2; i < parts.Length; i++)
        {
            yield return string.Join('.', parts[..i]);
        }
    }

    // Each dotnet test segment of the check, given the term termFor says for it (none: left alone).
    internal static string Rewrite(string check, Func<string, string?> termFor, bool platformTrait)
    {
        var result = check;
        var cursor = 0;
        foreach (var segment in CheckPaths.Segments(check))
        {
            var at = result.IndexOf(segment, cursor, StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }
            var widened = Widen(segment, termFor, platformTrait);
            result = string.Concat(result.AsSpan(0, at), widened, result.AsSpan(at + segment.Length));
            cursor = at + widened.Length;
        }
        return result;
    }

    private static string Widen(string segment, Func<string, string?> termFor, bool platformTrait)
    {
        var tokens = CheckPaths.Tokenize(segment);
        var start = tokens.Count > 0 && tokens[0].Value == "&" ? 1 : 0;
        if (tokens.Count < start + 2
            || !Path.GetFileNameWithoutExtension(tokens[start].Value).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || !tokens[start + 1].Value.Equals("test", StringComparison.OrdinalIgnoreCase))
        {
            return segment;
        }

        if (termFor(segment) is not { } term)
        {
            return segment;
        }
        var filters = TestFilters.Read(tokens.Skip(start + 2).Select(t => t.Value));
        if (filters.Any(f => TestFilters.IsPlatform(f.Option)))
        {
            if (!platformTrait)
            {
                return segment;
            }
            var traitOnly = filters.All(f => f.Option == TestFilters.Trait);
            var named = filters.Any(f => f.Value.Equals("Category=" + Category, StringComparison.OrdinalIgnoreCase));
            return traitOnly && !named ? TestFilters.Append(segment, TestFilters.Trait + " Category=" + Category) : segment;
        }

        for (var i = start + 2; i < tokens.Count; i++)
        {
            var value = tokens[i].Value;
            if (value == "--")
            {
                break;
            }
            string? expression = null;
            var prefix = "";
            var index = i;
            if (TestFilters.IsVsTest(value) && !value.Contains('=') && i + 1 < tokens.Count)
            {
                expression = tokens[i + 1].Value;
                index = i + 1;
            }
            else if (TestFilters.IsVsTest(value) && value.Contains('='))
            {
                prefix = TestFilters.VsTest + "=";
                expression = value[prefix.Length..];
            }
            if (expression is null)
            {
                continue;
            }
            if (expression.Contains(term, StringComparison.OrdinalIgnoreCase) || expression.Contains('\'') || expression.Length == 0)
            {
                return segment;
            }

            // The token's raw text, found again in the segment in token order, is what gets swapped.
            var cursor = 0;
            for (var t = 0; t < index; t++)
            {
                var found = segment.IndexOf(tokens[t].Raw, cursor, StringComparison.Ordinal);
                if (found < 0)
                {
                    return segment;
                }
                cursor = found + tokens[t].Raw.Length;
            }
            var raw = tokens[index].Raw;
            var where = segment.IndexOf(raw, cursor, StringComparison.Ordinal);
            if (where < 0)
            {
                return segment;
            }
            var replacement = $"{prefix}'({expression})|{term}'";
            return string.Concat(segment.AsSpan(0, where), replacement, segment.AsSpan(where + raw.Length));
        }
        return segment;
    }
}
