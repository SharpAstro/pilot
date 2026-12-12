using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1807: a <c>Layout.Builder.Button(...)</c> is given its width as an argument (<c>width:</c>, or <c>fill:</c> to take the room the row
/// offers). Widening it afterwards with <c>.WFixed(</c> or <c>.WStar(</c> puts the button's box at a width its label was never centred in, so
/// the label sits at the left. A button stored in a variable (<c>var b = Builder.Button(...);</c>) and widened later as <c>b.WFixed(</c> is caught too, and a
/// bare <c>Builder.Button(</c> counts as well as <c>Layout.Builder.Button(</c>. <c>.WStarUpToContent(</c> and <c>.WAuto(</c> do not set a width the label could be off centre in, and pass.
/// The scan reads the fluent chain after the call's closing parenthesis; when the call is one arm of a parenthesised ternary of two
/// Buttons, the chain after that closing parenthesis counts for both.
/// </summary>
[Trait("Category", "Invariant")]
public class ButtonWidthIsAnArgumentTests
{
    private const string Why = "pass width: or fill: to Builder.Button";

    private static readonly Regex Call = new(@"\bBuilder\.Button\(", RegexOptions.Compiled);
    private static readonly Regex Stored = new(@"(?:\bvar|[A-Z]\w*(?:<[^>]*>)?)\s+(\w+)\s*=\s*[^;=]*$", RegexOptions.Compiled);
    private static readonly Regex Widened = new(@"^\s*(\.\s*\w+\([^()]*(\([^()]*\)[^()]*)*\)\s*)*?\.\s*(WFixed|WStar)\(", RegexOptions.Compiled);

    /// <summary>The offending (line) numbers in a source text.</summary>
    internal static List<int> Scan(string source)
    {
        var found = new List<int>();
        foreach (Match call in Call.Matches(source))
        {
            var close = Closing(source, call.Index + call.Length - 1);
            if (close < 0)
            {
                continue;
            }
            var after = source[(close + 1)..];
            var hit = Widened.IsMatch(after);
            if (!hit)
            {
                // The ternary shape: (cond ? Button(...) : Button(...)).WFixed( : the chain follows the group's parenthesis.
                var group = Enclosing(source, call.Index);
                if (group >= 0 && IsOnlyGrouping(source, group) && Closing(source, group) is var end and > 0 && source[(group + 1)..end].Contains('?'))
                {
                    hit = Widened.IsMatch(source[(end + 1)..]);
                }
            }
            if (!hit)
            {
                // The stored shape: var b = Builder.Button(...); ... b.WFixed( : a variable widened later in the same text.
                var lineStart = source.LastIndexOf('\n', call.Index) + 1;
                var stored = Stored.Match(source[lineStart..call.Index]);
                if (stored.Success)
                {
                    hit = Regex.IsMatch(source[(close + 1)..], $@"\b{Regex.Escape(stored.Groups[1].Value)}\s*\.\s*(WFixed|WStar)\(");
                }
            }
            if (hit)
            {
                found.Add(source.AsSpan(0, call.Index).Count('\n') + 1);
            }
        }
        return found;
    }

    /// <summary>A parenthesis that only groups (an expression's own), not the argument list of a call such as HStack( or Add(.</summary>
    private static bool IsOnlyGrouping(string s, int open)
    {
        var i = open - 1;
        while (i >= 0 && char.IsWhiteSpace(s[i]))
        {
            i--;
        }
        return i < 0 || !(char.IsLetterOrDigit(s[i]) || s[i] is '_' or '>' or ')');
    }

    private static int Closing(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '"')
            {
                for (i++; i < s.Length && s[i] != '"'; i++)
                {
                    if (s[i] == '\\')
                    {
                        i++;
                    }
                }
            }
            else if (s[i] == '(')
            {
                depth++;
            }
            else if (s[i] == ')' && --depth == 0)
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>The index of the unmatched '(' that encloses <paramref name="index"/>, or -1.</summary>
    private static int Enclosing(string s, int index)
    {
        var depth = 0;
        for (var i = index - 1; i >= 0; i--)
        {
            if (s[i] == ')')
            {
                depth++;
            }
            else if (s[i] == '(' && depth-- == 0)
            {
                return i;
            }
        }
        return -1;
    }

    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Pilot.slnx")))
        {
            dir = dir.Parent;
        }
        return Path.Combine((dir ?? throw new InvalidOperationException("Pilot.slnx not found above the test's folder")).FullName, "Pilot.Ui");
    }

    [Fact]
    public void NoBuilderButtonInPilotUiIsWidenedAfterwards()
    {
        var root = SourceRoot();
        var offences = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .SelectMany(f => Scan(File.ReadAllText(f)).Select(line => $"{Path.GetRelativePath(root, f)}:{line}: {Why}"))
            .ToList();
        offences.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("var b = Layout.Builder.Button(\"x\", k, go, t).WFixed(100f);")]
    [InlineData("var b = Layout.Builder.Button(\"x\", k, go, t, hit: new HitResult.ButtonHit(\"a\"))\n    .HFixed(28f)\n    .WFixed(100f);")]
    [InlineData("var b = Layout.Builder.Button(\"x\", k, go, t).WStar();")]
    [InlineData("var b = Layout.Builder.Button(\"x\", k, go, t);\nb.WFixed(100f);")]
    [InlineData("var b = Builder.Button(\"x\", k, go, t).WStar();")]
    [InlineData("var b = (on ? Layout.Builder.Button(\"x\", k, go, t) : Layout.Builder.Button(\"y\", k, go, t))\n    .WFixed(100f);")]
    public void PlantedWidenedButtonsAreCaught(string source) => Scan(source).ShouldNotBeEmpty();

    [Theory]
    [InlineData("var b = Layout.Builder.Button(\"x\", k, go, t, width: 100f);")]
    [InlineData("var b = Layout.Builder.Button(\"x\", k, go, t, fill: true).HFixed(28f);")]
    [InlineData("var b = Layout.Builder.Button(\"x\", k, go, t).WStarUpToContent();")]
    [InlineData("var b = Layout.Builder.Button(\"x\", k, go, t);\nvar c = Layout.Builder.Text(\"y\");\nc.WFixed(9f);")]
    [InlineData("var b = Layout.Builder.Button(\"x\", k, go, t).WithTooltip(\"a\"); var c = Layout.Builder.Text(\"y\").WFixed(9f);")]
    public void PlantedAcceptableButtonsPass(string source) => Scan(source).ShouldBeEmpty();
}
