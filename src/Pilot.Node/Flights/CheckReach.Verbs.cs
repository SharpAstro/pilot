using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The verb reach of a leg's check (pilot #1635 item 2): the Slow test classes that exercise the verbs and card kinds a change handles. PIL1410's
/// review-notes refusal added to FinishAsync went green in the plane and red in CI because HoldingPrReadyTests and NotesCapPrReadyTests, Slow
/// classes that call the finish verb, did not run in a leg's check. Plain reader and no process, like the type reach beside it: methods are read
/// from the sources, callers are found by a whole-word <c>Name(</c>, and a verb is a const string member of the plane's <c>Verbs</c> class.
/// </summary>
public static partial class CheckReach
{
    /// <summary>
    /// The most Slow classes one test project is widened by. The measurement comment on pilot #1635 timed the widened check of PIL1410's change (about
    /// 6 s) and PIL1190's (about 27 s); the Slow classes of a verb take seconds each, so a dozen stays in the range of the second of those. Past it the
    /// classes naming most of the change's identifiers are taken and the rest are left to CI, said in the done report.
    /// </summary>
    public const int MaxSlowClassesPerProject = 12;

    /// <summary>
    /// A method called from more than this many methods is a shared helper: it reaches every verb and says nothing, so the walk ends there. The
    /// measurement comment on pilot #1635 found the walk past such a helper reached nearly every Slow class of the project.
    /// </summary>
    public const int MaxCallers = 5;

    /// <summary>How many callers up the walk goes from a changed method (the dispatcher of PIL1410's shape is two up).</summary>
    public const int MaxDepth = 3;

    // What a change reaches in a product project: verb names (members of Verbs), card kind names and the identifiers the change names.
    private sealed record Hit(HashSet<string> Verbs, HashSet<string> Kinds, HashSet<string> Idents);

    private sealed record Method(string Name, int From, int To, int BodyLine, string Body, string File);

    private static readonly HashSet<string> s_keywords = new(StringComparer.Ordinal)
    {
        "this", "return", "null", "true", "false", "await", "async", "string", "class", "public", "private", "static", "void", "var", "else", "case",
        "throw", "const", "readonly", "internal", "break", "continue", "using", "namespace", "foreach", "while", "switch", "default", "base", "bool", "long",
    };

    // The verb reach of the diff per non-test project (its csproj path); a project with no hit is left out.
    private static Dictionary<string, Hit> VerbHits(string plane, string diff, Dictionary<string, List<string>> graph)
    {
        var result = new Dictionary<string, Hit>(StringComparer.OrdinalIgnoreCase);
        var perOwner = new Dictionary<string, List<(string File, string Source, HashSet<int> Lines)>>(StringComparer.OrdinalIgnoreCase);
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
            if (!perOwner.TryGetValue(owner, out var list))
            {
                perOwner[owner] = list = [];
            }
            list.Add((full, Blank(File.ReadAllText(full)), lines));
        }
        foreach (var (owner, changedFiles) in perOwner)
        {
            var verbs = VerbNames(owner, graph);
            if (verbs.Count == 0)
            {
                continue;
            }
            var methods = new List<Method>();
            foreach (var file in SourceFiles(PathFolder.Of(owner)))
            {
                methods.AddRange(Methods(file, Blank(File.ReadAllText(file))));
            }
            var hit = new Hit([], [], []);
            var changedMethods = new List<Method>();
            foreach (var (file, source, lines) in changedFiles)
            {
                var all = source.Split('\n');
                foreach (var line in lines.Where(l => l >= 1 && l <= all.Length))
                {
                    foreach (Match m in VerbUse().Matches(all[line - 1]))
                    {
                        if (verbs.Contains(m.Groups[1].Value))
                        {
                            hit.Verbs.Add(m.Groups[1].Value);
                        }
                    }
                    foreach (Match m in Identifier().Matches(all[line - 1]))
                    {
                        AddIdent(hit.Idents, m.Value);
                    }
                }
                foreach (var m in methods.Where(m => m.File.Equals(file, StringComparison.OrdinalIgnoreCase) && lines.Any(l => l >= m.From && l <= m.To)))
                {
                    changedMethods.Add(m);
                    AddIdent(hit.Idents, m.Name);
                    foreach (var section in Sections(m).Where(s => lines.Any(l => l >= s.From && l <= s.To)))
                    {
                        hit.Verbs.UnionWith(section.Verbs.Where(verbs.Contains));
                    }
                    foreach (Match k in RaisedKind().Matches(m.Body))
                    {
                        hit.Kinds.Add(k.Groups[1].Value.Split('.')[^1]);
                        AddIdent(hit.Idents, k.Groups[1].Value.Split('.')[^1]);
                    }
                }
            }
            Walk(changedMethods, methods, verbs, hit);
            if (hit.Verbs.Count > 0 || hit.Kinds.Count > 0)
            {
                result[owner] = hit;
            }
        }
        return result;
    }

    private static void AddIdent(HashSet<string> idents, string word)
    {
        if (word.Length >= 4 && !s_keywords.Contains(word))
        {
            idents.Add(word);
        }
    }

    // The callers of the changed methods, up to MaxDepth levels; a method called from more than MaxCallers methods ends the walk at it.
    private static void Walk(List<Method> changed, List<Method> methods, HashSet<string> verbs, Hit hit)
    {
        var seen = new HashSet<string>(changed.Select(m => m.Name), StringComparer.Ordinal);
        var current = seen.ToList();
        for (var depth = 0; depth < MaxDepth && current.Count > 0; depth++)
        {
            var next = new List<string>();
            foreach (var name in current)
            {
                var call = new Regex(@"\b" + Regex.Escape(name) + @"\s*\(", RegexOptions.CultureInvariant);
                var callers = methods.Where(m => m.Name != name && call.IsMatch(m.Body)).ToList();
                if (callers.Count > MaxCallers)
                {
                    continue;
                }
                foreach (var caller in callers)
                {
                    foreach (var section in Sections(caller).Where(s => call.IsMatch(s.Text)))
                    {
                        hit.Verbs.UnionWith(section.Verbs.Where(verbs.Contains));
                    }
                    if (seen.Add(caller.Name))
                    {
                        next.Add(caller.Name);
                    }
                }
            }
            current = next;
        }
    }

    private sealed record Section(IReadOnlyList<string> Verbs, int From, int To, string Text);

    // The 'case Verbs.X:' sections and 'Verbs.X =>' arms of a method body, each to the next label or the end of the body.
    private static List<Section> Sections(Method m)
    {
        var labels = new List<(int Index, List<string> Verbs)>();
        foreach (Match c in CaseLabel().Matches(m.Body))
        {
            labels.Add((c.Index, [c.Groups[1].Value]));
        }
        foreach (Match a in ArmLabel().Matches(m.Body))
        {
            labels.Add((a.Index, [.. VerbUse().Matches(a.Value).Select(x => x.Groups[1].Value)]));
        }
        labels.Sort((x, y) => x.Index.CompareTo(y.Index));
        var sections = new List<Section>();
        for (var i = 0; i < labels.Count; i++)
        {
            var end = i + 1 < labels.Count ? labels[i + 1].Index : m.Body.Length;
            var text = m.Body[labels[i].Index..end];
            var from = m.BodyLine + m.Body.AsSpan(0, labels[i].Index).Count('\n');
            sections.Add(new Section(labels[i].Verbs, from, from + text.AsSpan().Count('\n'), text));
        }
        return sections;
    }

    [GeneratedRegex(@"case\s+Verbs\.(\w+)\s*:")]
    private static partial Regex CaseLabel();

    [GeneratedRegex(@"(?:Verbs\.\w+\s*(?:\bor\b\s*)?)+=>")]
    private static partial Regex ArmLabel();

    [GeneratedRegex(@"\bVerbs\.(\w+)")]
    private static partial Regex VerbUse();

    [GeneratedRegex(@"\bRaiseCard\s*\(\s*[^,()]+,\s*([\w.]+)\s*,")]
    private static partial Regex RaisedKind();

    [GeneratedRegex(@"[A-Za-z_]\w*")]
    private static partial Regex Identifier();

    // The const string members of the Verbs class found in the project or what it references.
    private static HashSet<string> VerbNames(string owner, Dictionary<string, List<string>> graph)
    {
        foreach (var project in Closure(owner, graph).Prepend(owner).Where(p => !FilterTerms.IsTestProject(p)))
        {
            foreach (var file in SourceFiles(PathFolder.Of(project)))
            {
                var text = File.ReadAllText(file);
                if (!VerbsClass().IsMatch(text))
                {
                    continue;
                }
                var start = VerbsClass().Match(text).Index;
                var names = new HashSet<string>(ConstString().Matches(text, start).Select(m => m.Groups[1].Value), StringComparer.Ordinal);
                if (names.Count > 0)
                {
                    return names;
                }
            }
        }
        return [];
    }

    [GeneratedRegex(@"\bstatic\s+(?:partial\s+)?class\s+Verbs\b")]
    private static partial Regex VerbsClass();

    [GeneratedRegex(@"\bconst\s+string\s+(\w+)\s*=")]
    private static partial Regex ConstString();

    private static IEnumerable<string> SourceFiles(string folder) =>
        Directory.EnumerateFiles(folder, "*.cs", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
            .Where(f => !Path.GetRelativePath(folder, f).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p is "bin" or "obj" || p.StartsWith('.') && p.Length > 1))
            .Order(StringComparer.Ordinal);

    // The methods (declaration line to closing brace, body text) of a blanked source; a type or namespace is a container, a method is a
    // header with parentheses directly in one, an expression-bodied one ends at its semicolon.
    private static List<Method> Methods(string file, string s)
    {
        var methods = new List<Method>();
        var stack = new Stack<(bool Container, string? Name, int From, int BodyStart, int BodyLine)>();
        var headerStart = 0;
        var headerLine = 1;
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
                var header = s[headerStart..i];
                var container = ContainerWord().IsMatch(header);
                var (name, from) = !container && (stack.Count == 0 || stack.Peek().Container) ? Signature(header, headerLine) : (null, 0);
                stack.Push((container, name, from, i + 1, line));
                headerStart = i + 1;
                headerLine = line;
            }
            else if (c == '}')
            {
                if (stack.Count > 0 && stack.Pop() is { Name: { } name } open)
                {
                    methods.Add(new Method(name, open.From, line, open.BodyLine, s[open.BodyStart..i], Path.GetFullPath(file)));
                }
                headerStart = i + 1;
                headerLine = line;
            }
            else if (c == ';')
            {
                var header = s[headerStart..i];
                if ((stack.Count == 0 || stack.Peek().Container) && header.Contains("=>", StringComparison.Ordinal) && Signature(header, headerLine) is ({ } name, var from))
                {
                    methods.Add(new Method(name, from, line, from, header, Path.GetFullPath(file)));
                }
                headerStart = i + 1;
                headerLine = line;
            }
        }
        return methods;
    }

    [GeneratedRegex(@"\b(?:class|struct|interface|record|enum|namespace)\b")]
    private static partial Regex ContainerWord();

    [GeneratedRegex(@"\[[^\[\]]*\]")]
    private static partial Regex Attribute();

    [GeneratedRegex(@"(\w+)\s*(?:<[^<>()]*>)?\s*\(")]
    private static partial Regex NameBeforeParen();

    // The name and first line of a method header; null when it is no method (a field, a property, an initialiser).
    private static (string? Name, int From) Signature(string header, int headerLine)
    {
        var h = Attribute().Replace(header, m => new string(m.Value.Select(ch => ch == '\n' ? '\n' : ' ').ToArray()));
        var paren = h.IndexOf('(');
        if (paren < 0 || Regex.IsMatch(h[..paren], @"=(?!>)"))
        {
            return (null, 0);
        }
        var match = NameBeforeParen().Match(h);
        if (!match.Success)
        {
            return (null, 0);
        }
        return (match.Groups[1].Value, headerLine + h.AsSpan(0, match.Index).Count('\n'));
    }

    // The class as VSTest's FullyQualifiedName writes it: a nested type joined with '+', as FilterTerms.Forms gives it first.
    private static string ClassName(FilterTerms.TypeInfo t) => (t.Ns.Length == 0 ? "" : t.Ns + ".") + t.Chain;

    // How often the token occurs in the text: a class dense in a changed method's words is about it, a long one holding them once is not.
    private static int Occurrences(string text, string token)
    {
        var n = 0;
        for (var i = text.IndexOf(token, StringComparison.Ordinal); i >= 0; i = text.IndexOf(token, i + token.Length, StringComparison.Ordinal))
        {
            n++;
        }
        return n;
    }

    [GeneratedRegex(@"[A-Z][a-z]+|[a-z]+|[A-Z]+(?![a-z])")]
    private static partial Regex CamelPart();

    [GeneratedRegex(@"Trait\s*\(\s*""Category""\s*,\s*(?:""Slow""|[\w.]*\bSlow\b)")]
    private static partial Regex SlowTrait();

    // The non-abstract test classes of the project with a Slow test (the trait on a method, the class or a base class, read by the file) whose
    // file names Verbs.X for a reached verb or a reached card kind; at most MaxSlowClassesPerProject, the files naming most of the change's
    // identifiers first, and how many were left.
    private static (List<string> Classes, int Left) SlowClassesOf(FilterTerms.Project project, ILookup<string, FilterTerms.TypeInfo> byName, List<Hit> hits)
    {
        if (hits.Count == 0)
        {
            return ([], 0);
        }
        var verbs = hits.SelectMany(h => h.Verbs).Distinct(StringComparer.Ordinal).ToList();
        var kinds = hits.SelectMany(h => h.Kinds).Distinct(StringComparer.Ordinal).ToList();
        var idents = hits.SelectMany(h => h.Idents).Distinct(StringComparer.Ordinal).ToList();
        var names = verbs.Select(v => @"\bVerbs\." + Regex.Escape(v) + @"\b").Concat(kinds.Select(k => @"\b" + Regex.Escape(k) + @"\b")).ToList();
        if (names.Count == 0)
        {
            return ([], 0);
        }
        var naming = new Regex(string.Join('|', names), RegexOptions.CultureInvariant);
        // The changed identifiers and their camel-case parts (NotesLegRefusal: Notes, Refusal): a class about the same thing shares a part.
        var tokens = idents.Concat(idents.SelectMany(i => CamelPart().Matches(i).Select(m => m.Value).Where(p => p.Length >= 4)))
            .Distinct(StringComparer.Ordinal).ToList();
        string TextOf(FilterTerms.TypeInfo t) => project.Files.FirstOrDefault(f => f.Path == t.File).Text ?? "";
        bool IsSlow(FilterTerms.TypeInfo t, HashSet<FilterTerms.TypeInfo> seen) =>
            seen.Add(t) && (SlowTrait().IsMatch(TextOf(t)) || t.Bases.SelectMany(b => byName[b]).Any(b => IsSlow(b, seen)));
        var candidates = project.Types
            .Where(t => !t.Abstract && FilterTerms.Inherited(t, byName, []).Count > 0 && naming.IsMatch(TextOf(t)) && IsSlow(t, []))
            .Select(t => (Name: ClassName(t), Text: TextOf(t)))
            .GroupBy(x => x.Name, StringComparer.Ordinal).Select(g => g.First())
            .ToList();
        // A token every candidate holds (flight, report) says nothing; one few hold (a changed method's own words) says most.
        var weight = tokens.ToDictionary(k => k, k => Math.Log((double)candidates.Count / Math.Max(1, candidates.Count(c => c.Text.Contains(k, StringComparison.Ordinal)))), StringComparer.Ordinal);
        var found = candidates
            .Select(c => (c.Name, Score: tokens.Where(k => weight[k] > 0).Sum(k => weight[k] * Occurrences(c.Text, k)) / Math.Max(1, c.Text.Count(ch => ch == '\n'))))
            .OrderByDescending(x => x.Score).ThenBy(x => x.Name, StringComparer.Ordinal)
            .ToList();
        return ([.. found.Take(MaxSlowClassesPerProject).Select(x => x.Name).Order(StringComparer.Ordinal)], Math.Max(0, found.Count - MaxSlowClassesPerProject));
    }
}
