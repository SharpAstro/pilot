using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1516, PIL1511:R2.3: a wait for a child's exit always has a deadline of its own and never races ContainedProcess's Exited handlers, so no
/// source under src calls <c>Process.WaitForExitAsync</c> directly. The node waits through <c>ProcessContainment.WaitForExitAsync</c>, Pilot.Node.Tests
/// through <see cref="ExitWait"/> (which calls it), and Pilot.Gui.Tests, which does not reference Pilot.Node, through its own <c>BoundedExit</c>.
/// This reads every .cs under src (bin and obj excluded) and fails naming file and line for a <c>.WaitForExitAsync(</c> on a Process outside those two files.
/// A Process wait takes no argument or one (a token); the <c>IWatchdogHost.WaitForExitAsync(int pid, TimeSpan max, CancellationToken)</c> overload and its fakes take
/// more, so they are told apart by that signature, not by a file allowlist. <c>ProcessContainment.WaitForExitAsync</c> calls are the helper itself.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed class ExitWaitGuardTests
{
    /// <summary>The only two files that may call Process.WaitForExitAsync: the node's shared helper and the Gui tests' own bounded one (relative to src).</summary>
    private static readonly string[] HelperFiles = ["Pilot.Node/Flights/ProcessContainment.cs", "Pilot.Gui.Tests/BoundedExit.cs"];

    private static readonly Regex Call = new(@"(?<!ProcessContainment)\.WaitForExitAsync\s*\(", RegexOptions.Compiled);

    [Fact]
    public void NoSourceWaitsOnAProcessWithProcessWaitForExitAsyncOutsideTheHelpers()
    {
        var src = CardKindTests.Src.Value;
        var offences = new List<string>();
        foreach (var path in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(src, path).Replace('\\', '/');
            if (relative.Split('/').Any(part => part is "bin" or "obj") || HelperFiles.Contains(relative, StringComparer.Ordinal))
            {
                continue;
            }

            offences.AddRange(ProcessWaits(File.ReadAllText(path)).Select(line => $"{relative}:{line}"));
        }

        offences.ShouldBeEmpty("a wait for a child's exit goes through ProcessContainment.WaitForExitAsync(process, max, time, token) (Pilot.Node.Tests: ExitWait.ForAsync, Pilot.Gui.Tests: BoundedExit.WaitAsync), never Process.WaitForExitAsync");
    }

    // The sample sources are built from this name so that this file holds no call of its own for the scan to find.
    private const string Wait = "WaitForExit" + "Async";

    [Fact]
    public void TheScanFindsAProcessWaitAndLeavesThePidOverloadAndTheHelperAlone()
    {
        ProcessWaits($"await process.{Wait}(Ct);{Environment.NewLine}await p.{Wait}();").ToArray().ShouldBe([1, 2]);
        ProcessWaits($"await child{Environment.NewLine}    .{Wait}({Environment.NewLine}        cts.Token);").ToArray().ShouldBe([2]);
        ProcessWaits($"await process.{Wait}(Foo(a, b));").ToArray().ShouldBe([1]);
        ProcessWaits($"await host.{Wait}(pid, EntryCheck, cancellationToken);").ShouldBeEmpty();
        ProcessWaits($"return inner.{Wait}(pid, max, cancellationToken);").ShouldBeEmpty();
        ProcessWaits($"public Task<WatchdogExit?> {Wait}(int pid, TimeSpan max, CancellationToken cancellationToken)").ShouldBeEmpty();
        ProcessWaits($"await Flights.ProcessContainment.{Wait}(process, max, TimeProvider.System, token);").ShouldBeEmpty();
        // Verbatim, raw and char literals holding a comma or a quote must not change the argument count (PIL1516:R1.4).
        // The samples are verbatim strings here, so a quote is doubled in them.
        ProcessWaits("await p." + Wait + "(@\"a, \"\"b\"\", c\");").ToArray().ShouldBe([1]);
        ProcessWaits("await p." + Wait + "(\"\"\"a, b\"\"\", ',');").ShouldBeEmpty();
        ProcessWaits("await host." + Wait + "(pid, '\"', ct);").ShouldBeEmpty();
        // These four differ between the fixed scan and a plain-string-only one (PIL1516:R2.1, R2.2, R3.1): the old scan read a verbatim string's closing quote after a backslash as escaped, so it ran to the end of the source (the call was never found) or counted a second argument.
        ProcessWaits("await p." + Wait + "(@\"C:\\dir\\\");").ToArray().ShouldBe([1]);
        ProcessWaits("await p." + Wait + "(\"\"\"a \" , b\"\"\");").ToArray().ShouldBe([1]);
        ProcessWaits("await p." + Wait + "('\"');").ToArray().ShouldBe([1]);
        ProcessWaits("await p." + Wait + "(@\"\"\"a\");").ToArray().ShouldBe([1]);
        ProcessWaits($"// await process.{Wait}(Ct);{Environment.NewLine}/// see X.{Wait}(Process)").ShouldBeEmpty();
    }

    /// <summary>The 1-based lines of every <c>.WaitForExitAsync(</c> in <paramref name="source"/> that is shaped like a Process wait (no argument or one) and not in a comment.</summary>
    internal static IEnumerable<int> ProcessWaits(string source)
    {
        foreach (Match match in Call.Matches(source))
        {
            var lineStart = source.LastIndexOf('\n', match.Index) + 1;
            if (source.AsSpan(lineStart, match.Index - lineStart).TrimStart().StartsWith("//"))
            {
                continue;
            }

            if (ArgumentCount(source, match.Index + match.Length) <= 1)
            {
                yield return source.AsSpan(0, match.Index).Count('\n') + 1;
            }
        }
    }

    /// <summary>The number of top-level arguments of the call whose opening parenthesis ends just before <paramref name="start"/>.</summary>
    private static int ArgumentCount(string source, int start)
    {
        var depth = 0;
        var arguments = 0;
        var any = false;
        for (var i = start; i < source.Length; i++)
        {
            var c = source[i];
            switch (c)
            {
                case '"' or '\'':
                    i = SkipLiteral(source, i);
                    any = true;
                    break;
                case '(' or '[' or '{':
                    depth++;
                    any = true;
                    break;
                case ')' or ']' or '}':
                    if (depth == 0)
                    {
                        return any ? arguments + 1 : 0;
                    }
                    depth--;
                    break;
                case ',' when depth == 0:
                    arguments++;
                    break;
                default:
                    any |= !char.IsWhiteSpace(c);
                    break;
            }
        }

        return int.MaxValue;
    }

    /// <summary>
    /// The index of the last character of the literal opening at <paramref name="open"/>: a plain string, a verbatim one (<c>@"..."</c>, where a doubled quote is one),
    /// a raw one (three or more quotes) or a char such as <c>'"'</c> (PIL1516:R1.4). An interpolated string is read as its plain or verbatim kind.
    /// </summary>
    internal static int SkipLiteral(string source, int open)
    {
        var last = source.Length - 1;
        if (source[open] == '\'')
        {
            for (var i = open + 1; i < source.Length; i++)
            {
                if (source[i] == '\\')
                {
                    i++;
                }
                else if (source[i] == '\'')
                {
                    return i;
                }
            }

            return last;
        }

        // A verbatim string is read first: in @"""a" the doubled quote is an escaped quote, not the start of a raw string (PIL1516:R2.2).
        var verbatim = open > 0 && (source[open - 1] == '@' || (open > 1 && source[open - 1] == '$' && source[open - 2] == '@'));
        var quotes = 1;
        while (open + quotes < source.Length && source[open + quotes] == '"')
        {
            quotes++;
        }

        if (!verbatim && quotes >= 3)
        {
            var end = source.IndexOf(new string('"', quotes), open + quotes, StringComparison.Ordinal);
            return end < 0 ? last : end + quotes - 1;
        }

        if (!verbatim && quotes == 2)
        {
            return open + 1; // an empty string
        }

        for (var i = open + 1; i < source.Length; i++)
        {
            if (source[i] == '\\' && !verbatim)
            {
                i++;
            }
            else if (source[i] == '"')
            {
                if (verbatim && i + 1 < source.Length && source[i + 1] == '"')
                {
                    i++;
                }
                else
                {
                    return i;
                }
            }
        }

        return last;
    }
}
