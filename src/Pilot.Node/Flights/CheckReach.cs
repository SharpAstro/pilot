using System.Text;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A leg's check widened to the tests its change reaches (pilot #1635 item 1). A leg's check names the test classes it adds, so a change
/// to a type that other projects' tests read (PIL1190: <c>FlightPhases.QueuedText</c> in Pilot.Contracts, read by FlightPhaseTests and
/// FlightMapStateTests of Pilot.Gui.Tests) went green in the plane and red in CI's fifth run. For every non-test project the flight's diff
/// changes, each test project that references it (directly or through other projects) runs the test classes whose source names a changed
/// type. Pure and process-free: the project graph is read from the plane's <c>*.csproj</c> files and the types from the sources with a plain
/// reader, the changed lines from a <c>git diff -U0</c> text.
/// </summary>
public static partial class CheckReach
{
    /// <summary>
    /// The most reading classes one test project is widened by. Past it the project gets the invariants alone and CI runs the rest: the
    /// measurement comment on pilot #1635 found the whole-project fallback too slow for a finish (a Pilot.Gui.Tests page sweep runs minutes),
    /// while a few dozen classes stay in the range of the invariants.
    /// </summary>
    public const int MaxClassesPerProject = 25;

    /// <summary>The widened check, and the notes of what is left to CI (never silent: the done leg's report carries them).</summary>
    public sealed record Result(string Check, List<string> LeftToCi);

    private sealed record Span(string Name, int From, int To);

    /// <summary>The test projects a diff reaches and the classes in each that read a changed type, as the unit tests pin them.</summary>
    public sealed record Reached(string Folder, List<string> Classes, bool HasInvariants, List<string>? SlowClasses = null, int SlowLeft = 0);

    /// <summary>Widens <paramref name="check"/> by the tests the <paramref name="diff"/> (<c>git diff -U0</c> text) reaches in <paramref name="plane"/>.</summary>
    public static Result Widen(string check, string plane, string diff)
    {
        var none = new Result(check, []);
        if (string.IsNullOrWhiteSpace(diff) || !Directory.Exists(plane))
        {
            return none;
        }
        try
        {
            var targets = FilterTerms.Targets(check, plane);
            // Only a check with at least one filtered VSTest dotnet test is widened.
            if (!targets.Any(t => Filters(t).Count > 0))
            {
                return none;
            }
            var reached = Of(plane, diff);
            if (reached.Count == 0)
            {
                return none;
            }
            return Apply(check, plane, targets, reached);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return none;
        }
    }

    // The VSTest filter expressions of a target's segment; none for a Platform segment or one with no filter.
    private static List<string> Filters(FilterTerms.Target target)
    {
        var tokens = CheckPaths.Tokenize(target.Segment);
        var start = tokens.Count > 0 && tokens[0].Value == "&" ? 1 : 0;
        var filters = TestFilters.Read(tokens.Skip(start + 2).TakeWhile(t => t.Value != "--").Select(t => t.Value));
        return filters.Any(f => TestFilters.IsPlatform(f.Option)) ? [] : [.. filters.Where(f => TestFilters.IsVsTest(f.Option)).Select(f => f.Value)];
    }

    private static bool RunsPlatform(FilterTerms.Target target)
    {
        var tokens = CheckPaths.Tokenize(target.Segment);
        var start = tokens.Count > 0 && tokens[0].Value == "&" ? 1 : 0;
        return TestFilters.Read(tokens.Skip(start + 2).TakeWhile(t => t.Value != "--").Select(t => t.Value)).Any(f => TestFilters.IsPlatform(f.Option));
    }

    private static string Key(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    // ---- what the diff reaches ----

    /// <summary>The test projects (folders) the diff reaches with the reading classes of each, in folder order.</summary>
    public static List<Reached> Of(string plane, string diff)
    {
        var graph = Graph(plane);
        var changed = ChangedTypes(plane, diff, graph);
        var verbHits = VerbHits(plane, diff, graph);
        var reached = new List<Reached>();
        foreach (var (test, refs) in graph.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!FilterTerms.IsTestProject(test))
            {
                continue;
            }
            var closure = Closure(test, graph);
            var types = closure.Where(changed.ContainsKey).SelectMany(p => changed[p]).Distinct(StringComparer.Ordinal).ToList();
            var hits = closure.Where(verbHits.ContainsKey).Select(p => verbHits[p]).ToList();
            if (types.Count == 0 && hits.Count == 0)
            {
                continue;
            }
            var folder = PathFolder.Of(test);
            if (FilterTerms.Load([folder], plane) is not { } project)
            {
                continue;
            }
            var byName = project.Types.ToLookup(t => t.Simple, StringComparer.Ordinal);
            var classes = new List<string>();
            if (types.Count > 0)
            {
                var words = new Regex(@"\b(?:" + string.Join('|', types.Select(Regex.Escape)) + @")\b", RegexOptions.CultureInvariant);
                classes = project.Types
                    .Where(t => !t.Abstract && FilterTerms.Inherited(t, byName, []).Count > 0
                        && project.Files.FirstOrDefault(f => f.Path == t.File) is { } file && words.IsMatch(file.Text))
                    .Select(t => ClassName(t))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            }
            var (slow, slowLeft) = SlowClassesOf(project, byName, hits);
            classes.RemoveAll(slow.Contains);
            var invariants = project.Files.Any(f => InvariantTrait().IsMatch(f.Text));
            if (classes.Count > 0 || invariants || slow.Count > 0)
            {
                reached.Add(new Reached(folder, classes, invariants, slow, slowLeft));
            }
        }
        return reached;
    }

    [GeneratedRegex(@"Trait\s*\([^)]*Invariant")]
    private static partial Regex InvariantTrait();

    // csproj path -> the csproj paths it references, every *.csproj under the plane (bin, obj, .git, .claude, node_modules skipped).
    private static Dictionary<string, List<string>> Graph(string plane)
    {
        var graph = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        queue.Enqueue(Key(plane));
        while (queue.Count > 0)
        {
            var dir = queue.Dequeue();
            foreach (var file in Directory.GetFiles(dir, "*.csproj"))
            {
                var refs = new List<string>();
                foreach (Match m in ProjectReference().Matches(File.ReadAllText(file)))
                {
                    var path = m.Groups[1].Value.Replace('\\', Path.DirectorySeparatorChar);
                    refs.Add(Path.GetFullPath(path, dir));
                }
                graph[Path.GetFullPath(file)] = refs;
            }
            foreach (var sub in Directory.GetDirectories(dir))
            {
                if (Path.GetFileName(sub) is not ("bin" or "obj" or ".git" or ".claude" or "node_modules"))
                {
                    queue.Enqueue(sub);
                }
            }
        }
        return graph;
    }

    [GeneratedRegex(@"<ProjectReference\s[^>]*?Include\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectReference();

    // Every project a project references, directly or through others (the project itself excluded).
    private static HashSet<string> Closure(string project, Dictionary<string, List<string>> graph)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>([project]);
        while (stack.Count > 0)
        {
            foreach (var next in graph.GetValueOrDefault(stack.Pop()) ?? [])
            {
                if (seen.Add(next))
                {
                    stack.Push(next);
                }
            }
        }
        return seen;
    }

    // The names of the types the diff changes, per non-test project (its csproj path).
    private static Dictionary<string, List<string>> ChangedTypes(string plane, string diff, Dictionary<string, List<string>> graph)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, lines) in Hunks(diff))
        {
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var full = Path.GetFullPath(path.Replace('/', Path.DirectorySeparatorChar), plane);
            if (!File.Exists(full) || OwnerOf(full, graph) is not { } owner || FilterTerms.IsTestProject(owner))
            {
                continue;
            }
            var spans = Spans(File.ReadAllText(full));
            var names = spans.Where(s => lines.Any(l => l >= s.From && l <= s.To)).Select(s => s.Name);
            if (!result.TryGetValue(owner, out var list))
            {
                result[owner] = list = [];
            }
            list.AddRange(names);
        }
        return result;
    }

    // The csproj whose folder is the nearest above the file.
    private static string? OwnerOf(string file, Dictionary<string, List<string>> graph)
    {
        var folders = graph.Keys.ToDictionary(k => Key(PathFolder.Of(k)), k => k, StringComparer.OrdinalIgnoreCase);
        for (var dir = Path.GetDirectoryName(file); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (folders.TryGetValue(Key(dir), out var csproj))
            {
                return csproj;
            }
        }
        return null;
    }

    // Per changed file (new side path) the changed line numbers of the new side. A deletion-only hunk counts at its position: the line before and after it.
    private static List<(string Path, HashSet<int> Lines)> Hunks(string diff)
    {
        var files = new List<(string, HashSet<int>)>();
        HashSet<int>? current = null;
        foreach (var raw in diff.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var path = line[4..].Trim('"');
                if (path == "/dev/null")
                {
                    current = null;
                    continue;
                }
                current = [];
                files.Add((path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path, current));
            }
            else if (current is not null && Hunk().Match(line) is { Success: true } m)
            {
                var start = int.Parse(m.Groups[1].Value);
                var count = m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 1;
                if (count == 0)
                {
                    current.Add(start);
                    current.Add(start + 1);
                }
                else
                {
                    for (var i = 0; i < count; i++)
                    {
                        current.Add(start + i);
                    }
                }
            }
        }
        return files;
    }

    [GeneratedRegex(@"^@@ -\d+(?:,\d+)? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex Hunk();

    // The declaration spans (first line of the declaring keyword to the closing brace, or the semicolon of a positional record) of the types of a source.
    private static List<Span> Spans(string source)
    {
        var s = Blank(source);
        var spans = new List<Span>();
        var stack = new Stack<(string? Name, int From)>();
        (string Name, int From)? pending = null;
        var line = 1;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '\n')
            {
                line++;
            }
            else if (c == '{')
            {
                stack.Push(pending is { } p ? (p.Name, p.From) : (null, line));
                pending = null;
            }
            else if (c == '}')
            {
                if (stack.Count > 0 && stack.Pop() is { Name: { } name } open)
                {
                    spans.Add(new Span(name, open.From, line));
                }
            }
            else if (c == ';')
            {
                if (pending is { } p)
                {
                    spans.Add(new Span(p.Name, p.From, line));
                }
                pending = null;
            }
            else if (char.IsLetter(c) || c == '_')
            {
                var from = i;
                while (i + 1 < s.Length && (char.IsLetterOrDigit(s[i + 1]) || s[i + 1] == '_'))
                {
                    i++;
                }
                var word = s[from..(i + 1)];
                if (word is "class" or "struct" or "interface" or "record" or "enum" && (from == 0 || s[from - 1] != '.'))
                {
                    var (name, end) = NextWord(s, i + 1);
                    if (word == "record" && name is "class" or "struct")
                    {
                        (name, end) = NextWord(s, end);
                    }
                    if (name.Length > 0 && name is not ("where" or "new"))
                    {
                        pending = (name, line);
                        line += s.AsSpan(i + 1, end - i - 1).Count('\n');
                        i = end - 1;
                    }
                }
            }
        }
        return spans;
    }

    private static (string Word, int End) NextWord(string s, int from)
    {
        var i = from;
        while (i < s.Length && char.IsWhiteSpace(s[i]))
        {
            i++;
        }
        var start = i;
        while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_'))
        {
            i++;
        }
        return (s[start..i], i);
    }

    // The source with comments, string and char literals blanked out (newlines kept), so braces and keywords inside them are not read.
    private static string Blank(string s)
    {
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            var next = i + 1 < s.Length ? s[i + 1] : '\0';
            int end;
            if (c == '/' && next == '/')
            {
                end = s.IndexOf('\n', i);
                end = end < 0 ? s.Length : end;
            }
            else if (c == '/' && next == '*')
            {
                end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? s.Length : end + 2;
            }
            else if (c is '"' or '$' or '@' && StringEnd(s, i) is { } stringEnd)
            {
                end = stringEnd;
            }
            else if (c == '\'')
            {
                end = i + 1;
                while (end < s.Length && s[end] != '\'' && s[end] != '\n')
                {
                    end += s[end] == '\\' ? 2 : 1;
                }
                end = Math.Min(end + 1, s.Length);
            }
            else
            {
                sb.Append(c);
                i++;
                continue;
            }
            for (var k = i; k < end; k++)
            {
                sb.Append(s[k] == '\n' ? '\n' : ' ');
            }
            i = end;
        }
        return sb.ToString();
    }

    // The index after a string literal (regular, verbatim, interpolated, raw) starting at i; null when none starts there.
    private static int? StringEnd(string s, int i)
    {
        var j = i;
        var verbatim = false;
        while (j < s.Length && s[j] is '$' or '@')
        {
            verbatim |= s[j] == '@';
            j++;
        }
        if (j >= s.Length || s[j] != '"')
        {
            return null;
        }
        var quotes = 0;
        while (j + quotes < s.Length && s[j + quotes] == '"')
        {
            quotes++;
        }
        if (quotes >= 3 && !verbatim)
        {
            var close = s.IndexOf(new string('"', quotes), j + quotes, StringComparison.Ordinal);
            return close < 0 ? s.Length : close + quotes;
        }
        j++;
        while (j < s.Length)
        {
            if (s[j] == '"')
            {
                if (verbatim && j + 1 < s.Length && s[j + 1] == '"')
                {
                    j += 2;
                    continue;
                }
                return j + 1;
            }
            j += s[j] == '\\' && !verbatim ? 2 : 1;
        }
        return s.Length;
    }

    // ---- the widened check ----

    private static Result Apply(string check, string plane, List<FilterTerms.Target> targets, List<Reached> reached)
    {
        var leftToCi = new List<string>();
        var widened = check;
        var extra = new List<(string Folder, string Filter)>();
        foreach (var r in reached)
        {
            var key = Key(r.Folder);
            var running = targets.Where(t => t.Projects.Any(p => Key(p).Equals(key, StringComparison.OrdinalIgnoreCase))).ToList();
            var name = Path.GetFileName(key);
            var classes = r.Classes;
            var slow = r.SlowClasses ?? [];
            if (r.SlowLeft > 0)
            {
                leftToCi.Add($"{name}: {slow.Count + r.SlowLeft} Slow test classes exercise the verbs the change handles, over the cap of {MaxSlowClassesPerProject}, so the check runs the {slow.Count} naming most of the change's identifiers and CI runs the other {r.SlowLeft}");
            }
            if (classes.Count > MaxClassesPerProject)
            {
                leftToCi.Add($"{name}: {classes.Count} test classes read a changed type, over the cap of {MaxClassesPerProject}, so the check runs its invariants alone and CI runs the {classes.Count} classes");
                classes = [];
            }
            if (running.Count > 0)
            {
                // One it runs with no filter, or with a Platform runner, is left alone; a filtered VSTest segment gets the classes it lacks ORed in.
                if (running.Any(t => Filters(t).Count == 0 || RunsPlatform(t)) || classes.Count + slow.Count == 0)
                {
                    continue;
                }
                var segment = running.First(t => Filters(t).Count > 0);
                var terms = segment.Terms.Where(t => t.Op == "~" && t.Property == "fullyqualifiedname").Select(t => t.Value).ToList();
                bool Lacks(string c) => !terms.Any(t => (c + ".").Contains(t, StringComparison.OrdinalIgnoreCase));
                var lacking = classes.Where(Lacks).ToList();
                var lackingSlow = slow.Where(Lacks).ToList();
                if (lacking.Count + lackingSlow.Count == 0)
                {
                    continue;
                }
                var term = string.Join('|', new[] { lacking.Count > 0 ? ClassTerm(lacking) : null, lackingSlow.Count > 0 ? SlowTerm(lackingSlow) : null }.OfType<string>());
                var first = segment.Segment;
                var taken = false;
                widened = InvariantChecks.Rewrite(widened, s =>
                {
                    if (taken || s.Trim() != first)
                    {
                        return null;
                    }
                    taken = true;
                    return term;
                }, platformTrait: false);
                continue;
            }
            if (classes.Count > 0 || slow.Count > 0)
            {
                var parts = new[] { classes.Count > 0 ? ClassTerm(classes) : null, slow.Count > 0 ? SlowTerm(slow) : null, "Category=" + InvariantChecks.Category };
                extra.Add((r.Folder, string.Join('|', parts.OfType<string>())));
            }
            else if (r.HasInvariants)
            {
                extra.Add((r.Folder, "Category=" + InvariantChecks.Category));
            }
        }
        if (extra.Count > 0)
        {
            var cwd = FinalFolder(check, plane);
            var configuration = Configuration(check);
            var sb = new StringBuilder(widened);
            foreach (var (folder, filter) in extra)
            {
                var relative = Path.GetRelativePath(cwd, folder).Replace('\\', '/');
                sb.Append(" && dotnet test ").Append(relative.Contains(' ') ? $"\"{relative}\"" : relative);
                if (configuration is not null)
                {
                    sb.Append(" -c ").Append(configuration);
                }
                sb.Append(" --filter '").Append(filter).Append('\'');
            }
            widened = sb.ToString();
        }
        return new Result(widened, leftToCi);
    }

    // (FullyQualifiedName~Ns.Class.|...) with the Slow tests left out, as one parenthesised term.
    private static string ClassTerm(IEnumerable<string> classes) =>
        "((" + string.Join('|', classes.Select(c => "FullyQualifiedName~" + c + ".")) + ")&Category!=Slow)";

    // Whole classes with their Slow tests: a leg's check runs them as the classes it names run, so they prove the verb the change handles.
    private static string SlowTerm(IEnumerable<string> classes) => "(" + string.Join('|', classes.Select(c => "FullyQualifiedName~" + c + ".")) + ")";

    // The folder the check's last segment runs in, following cd as FilterTerms.Targets does.
    private static string FinalFolder(string check, string plane)
    {
        string? here = Path.TrimEndingDirectorySeparator(Path.GetFullPath(plane));
        foreach (var segment in CheckPaths.Segments(check))
        {
            var tokens = CheckPaths.Tokenize(segment);
            if (tokens.Count > 0 && CheckPaths.IsCd(tokens))
            {
                here = CheckPaths.CdTarget(tokens) is { } target ? CheckPaths.Follow(here, target) : here;
                if (here is null)
                {
                    return Path.GetFullPath(plane);
                }
            }
        }
        return here ?? Path.GetFullPath(plane);
    }

    // The -c value of the check's dotnet segments (the first one that has it), null when none does.
    private static string? Configuration(string check)
    {
        foreach (var segment in CheckPaths.Segments(check))
        {
            var tokens = CheckPaths.Tokenize(segment);
            for (var i = 0; i + 1 < tokens.Count; i++)
            {
                if (tokens[i].Value is "-c" or "--configuration")
                {
                    return tokens[i + 1].Value;
                }
            }
        }
        return null;
    }
}
