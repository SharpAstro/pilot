using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2240: an <c>ExecuteAsync</c> under src/Pilot.Node never tells a failed round from a stop by the exception's type alone. gh's time limit throws
/// <see cref="OperationCanceledException"/> as a stop does, so a filter that leaves that type out (<c>ex is not OperationCanceledException</c>) lets it
/// out of the loop, which ends the loop or stops the host. Such a filter asks the stopping token too:
/// <c>ex is not OperationCanceledException || !stopping.IsCancellationRequested</c>. This reads the filters in every <c>ExecuteAsync</c> body and fails
/// naming file and line.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed class LoopCancelGuardTests
{
    private static readonly Regex Body = new(@"\bTask\s+ExecuteAsync\s*\(\s*CancellationToken\b", RegexOptions.Compiled);

    private static readonly Regex Filter = new(@"\Gwhen\s*\(", RegexOptions.Compiled);

    private static readonly Regex Negated = new(@"\bnot\b|!\s*\(", RegexOptions.Compiled);

    [Fact]
    public void NoLoopLeavesOutACancellationWithoutAskingItsStoppingToken()
    {
        var src = CardKindTests.Src.Value;
        var offences = new List<string>();
        var bodies = 0;
        foreach (var path in Directory.EnumerateFiles(Path.Combine(src, "Pilot.Node"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(src, path).Replace('\\', '/');
            if (relative.Split('/').Any(part => part is "bin" or "obj"))
            {
                continue;
            }
            var source = File.ReadAllText(path);
            bodies += Body.Count(source);
            offences.AddRange(TypeOnlyFilters(source).Select(line => $"{relative}:{line}"));
        }

        bodies.ShouldBeGreaterThan(30, "the scan finds the node's loops");
        offences.ShouldBeEmpty("a cancellation that is not the node's stop must not leave a loop: filter with (ex is not OperationCanceledException || !stopping.IsCancellationRequested)");
    }

    [Fact]
    public void TheScanFindsATypeOnlyFilterAndLeavesOneThatAsksTheTokenAlone()
    {
        const string Found = """
            protected override async Task ExecuteAsync(CancellationToken stopping)
            {
                // the node's loop, with a brace } in a comment and one in a string
                var text = "}";
                try { }
                catch (Exception ex) when (ex is not OperationCanceledException) { }
                catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException)) { }
            }
            """;
        const string Fine = """
            protected override async Task ExecuteAsync(CancellationToken stopping)
            {
                try { }
                catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested) { }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
                // catch (Exception ex) when (ex is not OperationCanceledException)
            }

            private void Look()
            {
                try { }
                catch (Exception ex) when (ex is not OperationCanceledException) { }
            }
            """;

        TypeOnlyFilters(Found).ToArray().ShouldBe([6, 7]);
        TypeOnlyFilters(Fine).ShouldBeEmpty();
    }

    /// <summary>The 1-based lines of each catch filter in an <c>ExecuteAsync</c> body that leaves out OperationCanceledException and reads no token.</summary>
    private static IEnumerable<int> TypeOnlyFilters(string source)
    {
        foreach (Match body in Body.Matches(source))
        {
            var depth = 0;
            for (var i = source.IndexOf('{', body.Index + body.Length); i >= 0 && i < source.Length; i++)
            {
                i = SkipNoise(source, i);
                if (source[i] == '{')
                {
                    depth++;
                }
                else if (source[i] == '}' && --depth == 0)
                {
                    break;
                }
                else if (Filter.Match(source, i) is { Success: true } filter)
                {
                    var condition = Condition(source, i + filter.Length);
                    if (condition.Contains("OperationCanceledException", StringComparison.Ordinal) && Negated.IsMatch(condition)
                        && !condition.Contains("IsCancellationRequested", StringComparison.Ordinal))
                    {
                        yield return source.AsSpan(0, i).Count('\n') + 1;
                    }
                }
            }
        }
    }

    /// <summary>Where <paramref name="i"/> is after a comment or a literal that starts there: its last character, or <paramref name="i"/> itself.</summary>
    private static int SkipNoise(string source, int i)
    {
        if (source[i] is '"' or '\'')
        {
            return ExitWaitGuardTests.SkipLiteral(source, i);
        }
        if (source[i] != '/' || i + 1 >= source.Length || source[i + 1] is not ('/' or '*'))
        {
            return i;
        }
        var line = source[i + 1] == '/';
        var end = source.IndexOf(line ? "\n" : "*/", i + 2, StringComparison.Ordinal);
        return end < 0 ? source.Length - 1 : line ? end : end + 1;
    }

    /// <summary>The text up to the parenthesis that closes the one ending just before <paramref name="start"/>.</summary>
    private static string Condition(string source, int start)
    {
        var depth = 0;
        for (var i = start; i < source.Length; i++)
        {
            i = SkipNoise(source, i);
            if (source[i] == '(')
            {
                depth++;
            }
            else if (source[i] == ')' && depth-- == 0)
            {
                return source[start..i];
            }
        }
        return source[start..];
    }
}
