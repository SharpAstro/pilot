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
/// constructor that sets the field.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed partial class NoNullForgivingTests
{
    /// <summary>One finding: where it is and what the line holds.</summary>
    public sealed record Site(string File, int Line, string Code)
    {
        public override string ToString() => $"{File}:{Line}  {Code}";
    }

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

    // A nullable warning by any of its names: CS8600 to CS8999 (the compiler's nullable range), the bare number 8600 and the word "nullable".
    [GeneratedRegex(@"^(?:(?:CS)?8[6-9]\d\d|nullable)$", RegexOptions.IgnoreCase)]
    private static partial Regex NullableWarning();

    // A file with no identifier, closing bracket, quote or angle bracket right before a "!" (and not "!=") holds no postfix "!", so it is not parsed.
    // A superset on purpose ("return !f" matches too): a false hit only costs a parse, a miss would hide a site.
    [GeneratedRegex(@"[A-Za-z0-9_)\]>""']\s*!(?!=)|#\s*(?:nullable|pragma)", RegexOptions.IgnoreCase)]
    private static partial Regex MayHoldASite();

    // A project or props file that turns nullable analysis off or silences its warnings has the same effect as a pragma in every source file.
    [GeneratedRegex(@"<Nullable>\s*disable\s*</Nullable>|<(?:NoWarn|WarningsNotAsErrors|TreatWarningsAsErrors)\b[^>]*>[^<]*(?:\b(?:CS)?8[6-9]\d\d\b|nullable)", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectSwitchesNullableOff();

    /// <summary>Every null-forgiving operator, <c>#nullable disable</c> and nullable-warning pragma in one source text. A file with
    /// <c>#if</c> is parsed again with every symbol it names defined, so no site hides in an inactive branch.</summary>
    public static IReadOnlyList<Site> Find(string file, string text)
    {
        var found = new SortedDictionary<(int Line, string Code), Site>();
        if (!MayHoldASite().IsMatch(text))
        {
            return [];
        }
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
                // "#pragma warning disable" with no code silences every warning, nullable ones included.
                case PragmaWarningDirectiveTriviaSyntax { DisableOrRestoreKeyword.RawKind: (int)SyntaxKind.DisableKeyword } pragma
                    when pragma.ErrorCodes.Count == 0 || pragma.ErrorCodes.Any(c => NullableWarning().IsMatch(c.ToString().Trim())):
                    Add(node, "#pragma warning disable");
                    break;
            }
        }
    }

    /// <summary>The lines of a project, props or targets file that switch nullable analysis off or its warnings away.</summary>
    public static IReadOnlyList<Site> FindInProject(string file, string text) =>
        [.. text.Split('\n').Select((l, i) => (l, i)).Where(x => ProjectSwitchesNullableOff().IsMatch(x.l)).Select(x => new Site(file, x.i + 1, "project: " + x.l.Trim()))];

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
        var projects = Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".csproj", StringComparison.Ordinal) || f.EndsWith(".props", StringComparison.Ordinal) || f.EndsWith(".targets", StringComparison.Ordinal))
            .Where(f => !Path.GetRelativePath(src, f).Replace('\\', '/').Split('/').Any(s => s is "bin" or "obj"));
        foreach (var f in projects)
        {
            foreach (var s in FindInProject(Path.GetRelativePath(src, f).Replace('\\', '/'), File.ReadAllText(f)))
            {
                all.Add(s);
            }
        }
        return [.. all.OrderBy(s => s.File, StringComparer.Ordinal).ThenBy(s => s.Line)];
    }

    [Fact]
    public void NoNullForgivingOperatorNullableDisableOrNullablePragmaIsUnderSrc()
    {
        var sites = FindAll();
        sites.Take(50).Select(s => s.ToString()).ShouldBeEmpty("null-forgiving x!, #nullable disable and nullable pragmas are not allowed (#1878; see PILOT.md):"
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
    public void FindsABarePragmaANumberOnlyCodeAndANullableCodeAmongOthers()
    {
        Find("a.cs", "#pragma warning disable\nclass C { }").Count.ShouldBe(1);
        Find("a.cs", "#pragma warning disable 8600\nclass C { }").Count.ShouldBe(1);
        Find("a.cs", "#pragma warning disable CS1591, CS8602\nclass C { }").Count.ShouldBe(1);
        Find("a.cs", "#nullable disable warnings\nclass C { }").Count.ShouldBe(1);
    }

    [Fact]
    public void FindsAProjectThatSwitchesNullableOffOrItsWarningsAway()
    {
        FindInProject("a.csproj", "<Nullable>disable</Nullable>").Count.ShouldBe(1);
        FindInProject("a.csproj", "<NoWarn>$(NoWarn);CS8618</NoWarn>").Count.ShouldBe(1);
        FindInProject("a.csproj", "<NoWarn>$(NoWarn);nullable</NoWarn>").Count.ShouldBe(1);
        FindInProject("a.csproj", "<Nullable>enable</Nullable>\n<NoWarn>$(NoWarn);CS1591;CS1573</NoWarn>").ShouldBeEmpty();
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
