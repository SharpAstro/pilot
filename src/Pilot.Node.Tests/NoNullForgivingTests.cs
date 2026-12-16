using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1878: no null-forgiving <c>x!</c> under src, in product code or tests, and no <c>#nullable disable</c> or nullable-warning
/// pragma to get round one. Every site is a null the compiler could not prove away: replace it by a pattern (<c>is { } x</c>),
/// by <c>?? throw new InvalidOperationException("what was missing")</c>, by a non-nullable type or required member, or by a
/// constructor that sets the field. <see cref="NotYetClean"/> lists the projects that still hold some, and can only shrink.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed partial class NoNullForgivingTests
{
    /// <summary>One finding: where it is and what the line holds.</summary>
    public sealed record Site(string File, int Line, string Code)
    {
        public override string ToString() => $"{File}:{Line}  {Code}";
    }

    /// <summary>
    /// The projects not yet clean: a path prefix under src and the sites left in it. A site belongs to the longest prefix that
    /// matches. The test fails when a prefix holds more than its count, when it holds fewer (lower the number, delete the entry at
    /// zero), and on any site outside the list. Never raise a number.
    /// </summary>
    private static readonly (string Prefix, int Count)[] NotYetClean =
    [
        ("Pilot.Node.Tests/", 2198),
        ("Pilot.Gui.Tests/", 733),
        ("Pilot.Node/Flights/", 268),
        ("Pilot.Node/", 132),
        ("Pilot.Ui/", 68),
        ("Pilot.Buddy/", 28),
        ("Pilot.Gui/", 10),
        ("Pilot.Tui/", 3),
    ];

    private static string Src()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Pilot.slnx")))
            {
                return Path.Combine(dir.FullName, "src");
            }
        }
        throw new InvalidOperationException("no folder holding src/Pilot.slnx above the test's directory");
    }

    [GeneratedRegex(@"^\s*#\s*(?:el)?if\b(.*)$", RegexOptions.Multiline)]
    private static partial Regex IfLine();

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"^(?:CS86\d\d|nullable)$", RegexOptions.IgnoreCase)]
    private static partial Regex NullableWarning();

    /// <summary>Every null-forgiving operator, <c>#nullable disable</c> and nullable-warning pragma in one source text. A file with
    /// <c>#if</c> is parsed again with every symbol it names defined, so no site hides in an inactive branch.</summary>
    public static IReadOnlyList<Site> Find(string file, string text)
    {
        var found = new SortedDictionary<(int Line, string Code), Site>();
        Scan(file, text, [], found);
        var symbols = IfLine().Matches(text)
            .SelectMany(m => Identifier().Matches(m.Groups[1].Value).Select(i => i.Value))
            .Where(s => s is not ("true" or "false"))
            .Distinct()
            .ToArray();
        if (symbols.Length > 0)
        {
            Scan(file, text, symbols, found);
        }
        return [.. found.Values];
    }

    private static void Scan(string file, string text, string[] symbols, SortedDictionary<(int Line, string Code), Site> found)
    {
        var tree = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(preprocessorSymbols: symbols));
        var lines = tree.GetText().Lines;
        void Add(SyntaxNode node, string label)
        {
            var line = tree.GetLineSpan(node.Span).StartLinePosition.Line;
            var code = lines[line].ToString().Trim();
            found.TryAdd((line + 1, label), new Site(file, line + 1, label + ": " + code));
        }
        foreach (var node in tree.GetRoot().DescendantNodes(descendIntoTrivia: true))
        {
            switch (node)
            {
                case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression }:
                    Add(node, "!");
                    break;
                case NullableDirectiveTriviaSyntax { SettingToken.RawKind: (int)SyntaxKind.DisableKeyword }:
                    Add(node, "#nullable disable");
                    break;
                case PragmaWarningDirectiveTriviaSyntax { DisableOrRestoreKeyword.RawKind: (int)SyntaxKind.DisableKeyword } pragma
                    when pragma.ErrorCodes.Any(c => NullableWarning().IsMatch(c.ToString().Trim())):
                    Add(node, "#pragma warning disable");
                    break;
            }
        }
    }

    private static List<Site> FindAll()
    {
        var src = Src();
        var files = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f =>
            {
                var rel = Path.GetRelativePath(src, f).Replace('\\', '/');
                return !rel.Split('/').Any(s => s is "bin" or "obj");
            })
            .ToArray();
        var all = new ConcurrentBag<Site>();
        // A small fixed degree: one thread took 3.9 s over the 1,900 files, two about 2.1 s.
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = 2 }, f =>
        {
            foreach (var s in Find(Path.GetRelativePath(src, f).Replace('\\', '/'), File.ReadAllText(f)))
            {
                all.Add(s);
            }
        });
        return [.. all.OrderBy(s => s.File, StringComparer.Ordinal).ThenBy(s => s.Line)];
    }

    [Fact]
    public void NoNewNullForgivingOperatorAppearsAndTheListOfUncleanProjectsOnlyShrinks()
    {
        var sites = FindAll();
        var problems = new List<string>();
        var byPrefix = NotYetClean.ToDictionary(e => e.Prefix, _ => new List<Site>());
        var outside = new List<Site>();
        foreach (var s in sites)
        {
            var owner = NotYetClean.Where(e => s.File.StartsWith(e.Prefix, StringComparison.Ordinal))
                .OrderByDescending(e => e.Prefix.Length).Select(e => e.Prefix).FirstOrDefault();
            if (owner is null)
            {
                outside.Add(s);
            }
            else
            {
                byPrefix[owner].Add(s);
            }
        }
        foreach (var s in outside.Take(50))
        {
            problems.Add("new: " + s);
        }
        if (outside.Count > 50)
        {
            problems.Add($"... and {outside.Count - 50} more outside the list");
        }
        foreach (var (prefix, count) in NotYetClean)
        {
            var have = byPrefix[prefix].Count;
            if (have > count)
            {
                problems.Add($"{prefix} holds {have}, more than the {count} listed; the new ones are:"
                    + Environment.NewLine + string.Join(Environment.NewLine, byPrefix[prefix].Take(20).Select(s => "  " + s)));
            }
            else if (have < count)
            {
                problems.Add($"{prefix} holds {have}, fewer than the {count} listed: lower its number in NotYetClean" + (have == 0 ? " (delete the entry)" : ""));
            }
        }
        problems.ShouldBeEmpty("null-forgiving x!, #nullable disable and nullable pragmas are not allowed (#1878; see PILOT.md):"
            + Environment.NewLine + "counts now: " + string.Join(", ", sites.GroupBy(s => s.File.Split('/')[0]).Select(g => g.Key + " " + g.Count())));
    }

    [Fact]
    public void FindsAPostfixBangOnAMemberAccess() =>
        Find("a.cs", "class C { void M(string? x) { var n = x!.Length; } }").Select(s => s.Line).ShouldBe([1]);

    [Fact]
    public void FindsNullBangAsAnArgument() =>
        Find("a.cs", "class C { void M() { F(null!); } void F(string s) { } }").Count.ShouldBe(1);

    [Fact]
    public void FindsDefaultBangInAnInitialiser() =>
        Find("a.cs", "class C { string a = default!; }").Count.ShouldBe(1);

    [Fact]
    public void FindsABangInsideAnInterpolatedStringHole() =>
        Find("a.cs", "class C { void M(string? x) { var s = $\"v {x!}\"; } }").Count.ShouldBe(1);

    [Fact]
    public void ReportsEachSiteOnItsLineWithTheCode()
    {
        var sites = Find("a.cs", "class C\n{\n    string? x;\n    int M() => x!.Length;\n}\n");
        sites.Count.ShouldBe(1);
        sites[0].Line.ShouldBe(4);
        sites[0].ToString().ShouldContain("a.cs:4");
        sites[0].Code.ShouldContain("x!.Length");
    }

    [Fact]
    public void FindsNullableDisableAndANullableWarningPragma()
    {
        Find("a.cs", "#nullable disable\nclass C { }").Count.ShouldBe(1);
        Find("a.cs", "#pragma warning disable CS8600\nclass C { }").Count.ShouldBe(1);
        Find("a.cs", "#pragma warning disable nullable\nclass C { }").Count.ShouldBe(1);
    }

    [Fact]
    public void FindsASiteInAnInactiveIfBranch() =>
        Find("a.cs", "class C {\n#if PILOT_DEBUG_INSPECTOR\n string? s; int n = s!.Length;\n#endif\n}").Count.ShouldBe(1);

    [Fact]
    public void IgnoresNotEqualsLogicalNotStringsCommentsAndOtherPragmas()
    {
        const string text = """
            #pragma warning disable CS1591
            #nullable enable
            class C
            {
                bool M(string? a, string? b, bool f)
                {
                    // x! in a comment
                    var s = "x! and null!";
                    var v = @"verbatim y!";
                    return a != b && !f && s.Length != 0 && v is not null;
                }
            }
            """;
        Find("a.cs", text).ShouldBeEmpty();
    }
}
