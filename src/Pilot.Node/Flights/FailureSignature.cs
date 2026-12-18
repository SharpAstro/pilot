using System.Text.RegularExpressions;

namespace Pilot.Node.Flights;

/// <summary>
/// What a failed run says is wrong, read from its log, and whether the PR it hit has anything to do with it. Pure: a log in, names and
/// signatures out. The signature is what makes one failure one investigation: the same test (or, with no failed test in the log,
/// the same normalised error line) failing again is the same bug seen again, in whichever PR.
/// </summary>
public static partial class FailureSignature
{
    /// <summary>One failed test: its full name (<c>Ns.Class.Method</c>, with its arguments when it is a theory row) and the assertion message it failed with.</summary>
    /// <param name="Test">The test's full name.</param>
    /// <param name="Message">The assertion message it failed with.</param>
    /// <param name="FailedIn">The jobs whose log lines carry the failure (from <c>--log-failed</c>'s prefix); null or empty when the log has none.</param>
    public sealed record TestFailure(string Test, string Message, IReadOnlyList<string>? FailedIn = null)
    {
        /// <summary>The jobs the test failed in; never null.</summary>
        public IReadOnlyList<string> Jobs => FailedIn ?? [];
    }

    // The most of a message kept: a Shouldly diff of a big object is pages.
    private const int MessageLimit = 600;

    // The most of an error signature kept.
    private const int ErrorLimit = 200;

    /// <summary>
    /// Every failed test in <paramref name="log"/>, once each, in the order they appear. xunit prints one failed test twice, as
    /// <c>[xUnit.net 00:00:12.34]     Ns.Class.Method [FAIL]</c> with the message on the lines after it, and as
    /// <c>  Failed Ns.Class.Method [10 s]</c> with <c>Error Message:</c> and the message under it; the second is the whole message and wins
    /// where both are there. GitHub's <c>--log-failed</c> puts <c>job&lt;TAB&gt;step&lt;TAB&gt;timestamp</c> in front of every line, which is stripped.
    /// Microsoft.Testing.Platform's detailed output is read too: <c>failed Ns.Class.Method(row) (3m 00s 001ms)</c>, or
    /// <c>failed (canceled) ...</c> when a timeout ended it, with the message under it; and <c>failed [Test Cleanup Failure (Ns.Class.Method(row))]</c>,
    /// which is the same test's and gives way to its own result's message. Run 42905294654 printed only these, so no test was read
    /// and an error line stood in for one (tianwen #2095).
    /// </summary>
    public static IReadOnlyList<TestFailure> Tests(string log)
    {
        var order = new List<string>();
        var viaXunit = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var viaBlock = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var jobsOf = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? name = null;
        List<string>? into = null;
        var inBlock = false;
        foreach (var raw in log.Split('\n'))
        {
            var line = Clean(raw);
            var fail = XunitFail().Match(line);
            if (fail.Success)
            {
                name = fail.Groups["name"].Value.Trim();
                inBlock = false;
                SeenIn(jobsOf, name, JobOf(raw));
                if (!viaXunit.TryGetValue(name, out into))
                {
                    order.Add(name);
                    viaXunit[name] = into = [];
                }
                continue;
            }
            var mtp = MtpFailed().Match(line);
            var cleanup = mtp.Success ? Match.Empty : MtpCleanupFailed().Match(line);
            if (mtp.Success || cleanup.Success)
            {
                name = (mtp.Success ? mtp : cleanup).Groups["name"].Value.Trim();
                SeenIn(jobsOf, name, JobOf(raw));
                if (!viaXunit.ContainsKey(name))
                {
                    order.Add(name);
                    viaXunit[name] = [];
                }
                // The test's own result says why it failed; a cleanup failure's message stands only while there is no result's.
                inBlock = mtp.Success || !viaBlock.ContainsKey(name);
                into = inBlock ? viaBlock[name] = [] : null;
                continue;
            }
            var failed = FailedLine().Match(line);
            if (failed.Success)
            {
                name = failed.Groups["name"].Value.Trim();
                inBlock = false;
                SeenIn(jobsOf, name, JobOf(raw));
                if (!viaXunit.ContainsKey(name))
                {
                    order.Add(name);
                    viaXunit[name] = [];
                }
                into = null;
                continue;
            }
            // A result line of any other outcome (a Passed or Skipped test) or an xunit [SKIP] line ends the report in hand: a skipped
            // test's block has its own "Error Message:" (its reason), which is not the failed test's before it (#931).
            if (OtherResult().IsMatch(line) || XunitSkip().IsMatch(line) || MtpOtherResult().IsMatch(line))
            {
                (into, inBlock, name) = (null, false, null);
                continue;
            }
            if (name is null)
            {
                continue;
            }
            // Past the first frame of a stack, or the run's summary, the report is over.
            var text = XunitPrefix().Replace(line, "").Trim();
            if (Summary().IsMatch(line))
            {
                (into, inBlock, name) = (null, false, null);
                continue;
            }
            if (text.StartsWith("Stack Trace:", StringComparison.Ordinal))
            {
                (into, inBlock) = (null, false);
                continue;
            }
            if (text == "Error Message:" && !XunitPrefix().IsMatch(line))
            {
                inBlock = true;
                into = viaBlock[name] = [];
                continue;
            }
            if (into is not null && (inBlock || XunitPrefix().IsMatch(line)) && text.Length > 0 && !text.StartsWith("at ", StringComparison.Ordinal)
                && !MtpNoise().IsMatch(text))
            {
                into.Add(MtpException().Replace(text, ""));
            }
        }
        return [.. order.Select(n => new TestFailure(n, Message(viaBlock.GetValueOrDefault(n) is { Count: > 0 } block ? block : viaXunit[n]), jobsOf.GetValueOrDefault(n) ?? []))];
    }

    // The job a raw log line is printed under (the first field of --log-failed's prefix); null for a line with none.
    private static string? JobOf(string raw)
    {
        var prefixed = LogPrefix().Match(Ansi().Replace(raw.TrimEnd('\r'), ""));
        return prefixed.Success && prefixed.Groups["job"].Value.Trim() is { Length: > 0 } job ? job : null;
    }

    private static void SeenIn(Dictionary<string, List<string>> jobsOf, string test, string? job)
    {
        if (job is null)
        {
            return;
        }
        if (!jobsOf.TryGetValue(test, out var jobs))
        {
            jobsOf[test] = jobs = [];
        }
        if (!jobs.Contains(job, StringComparer.Ordinal))
        {
            jobs.Add(job);
        }
    }

    private static string Message(List<string> lines)
    {
        var text = Space().Replace(string.Join(' ', lines), " ").Trim();
        return text.Length <= MessageLimit ? text : text[..(MessageLimit - 3)].TrimEnd() + "...";
    }

    /// <summary>A test's full name without its arguments: the name a theory's rows share.</summary>
    public static string NameOf(string test)
    {
        var args = test.IndexOf('(');
        return (args > 0 ? test[..args] : test).Trim();
    }

    /// <summary>
    /// The test's class, as the name's second to last part (<c>NodePlanetaryTests</c> of <c>Pilot.Node.Tests.NodePlanetaryTests.Method</c>);
    /// empty when the name is no dotted path of identifiers. A display-named theory row is not one: in
    /// <c>notifications | long | 500 wide | DPI 1.5 | 500 high(page: ...)</c> the dot is a number's, and splitting at it named the class
    /// "notifications | long | 500 wide | DPI 1", which no changed file matched (pilot #1258).
    /// </summary>
    public static string ClassOf(string test)
    {
        var name = NameOf(test);
        if (!DottedName().IsMatch(name))
        {
            return "";
        }
        var parts = name.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? parts[^2] : "";
    }

    /// <summary>The test as <c>Class.Method</c>: the short name a title uses.</summary>
    public static string ShortOf(string test) => TestFailures.Short(test);

    /// <summary>
    /// The signature of a failed test: its name without arguments, whatever it said, so the same test failing with a different timing
    /// in its message is the same investigation.
    /// </summary>
    public static string Of(TestFailure failure) => "test:" + NameOf(failure.Test);

    /// <summary>
    /// Whether the PR touches the test: one of the files it changes holds the test's class, as <c>Class.cs</c> or a part of it
    /// (<c>Class.Part.cs</c>). A failure in a test it does not touch is not its doing.
    /// </summary>
    public static bool Touches(string test, IEnumerable<string> changedFiles)
    {
        var cls = ClassOf(test);
        if (cls.Length == 0)
        {
            return false;
        }
        return changedFiles.Any(file =>
        {
            var name = file.Replace('\\', '/');
            name = name[(name.LastIndexOf('/') + 1)..];
            var dot = name.IndexOf('.', StringComparison.Ordinal);
            return string.Equals(dot < 0 ? name : name[..dot], cls, StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// The error signature of a log with no failed test in it: the first line that reports an error, with its numbers, paths and shas
    /// taken out (so the same error at another time, in another checkout or at another commit reads the same), as <c>error:...</c>.
    /// Null with nothing to say.
    /// </summary>
    public static string? ForError(string log)
    {
        if (ErrorLineOf(Reported(log)) is not { } line)
        {
            return null;
        }
        var text = Normalise(line);
        return text.Length == 0 ? null : "error:" + (text.Length <= ErrorLimit ? text : text[..ErrorLimit].TrimEnd());
    }

    /// <summary>The line <see cref="ForError"/> read, as it is in the log (cleaned, not normalised); null with none.</summary>
    public static string? ErrorText(string log)
    {
        if (ErrorLineOf(Reported(log)) is not { } line)
        {
            return null;
        }
        var text = Space().Replace(line, " ").Trim();
        return text.Length <= 300 ? text : text[..297] + "...";
    }

    // The first line that reports an error and names one; else the first that reports only a step's exit code; else the first line.
    private static string? ErrorLineOf(List<string> lines) =>
        lines.FirstOrDefault(l => ErrorLine().IsMatch(l) && !StepExit().IsMatch(l)) ?? lines.FirstOrDefault(l => ErrorLine().IsMatch(l)) ?? lines.FirstOrDefault();

    /// <summary>
    /// Whether the log names what failed: a failed test, or a line that reports an error and says more than that a step ended with an exit
    /// code. One that names nothing says nothing of whose the failure is, so nothing is filed from it as not the PR's (pilot #1217).
    /// </summary>
    public static bool NamesAFailure(string log) => Tests(log).Count > 0 || Reported(log).Any(l => ErrorLine().IsMatch(l) && !StepExit().IsMatch(l));

    /// <summary>
    /// Whether <paramref name="text"/> (a failure's assertion message or error line) names one of <paramref name="changedFiles"/> by its file
    /// name, as <c>CoreStars.cs: 1 (allowed 0)</c> named the file its PR changed (pilot #1217): the failure is then the PR's own. A file
    /// with no extension is no name to look for.
    /// </summary>
    public static bool NamesAChangedFile(string text, IEnumerable<string> changedFiles) =>
        text.Length > 0 && changedFiles.Select(f => f.Replace('\\', '/')).Select(f => f[(f.LastIndexOf('/') + 1)..]).Where(n => n.Contains('.', StringComparison.Ordinal))
            .Any(n => Regex.IsMatch(text, $@"(?<![\w.-]){Regex.Escape(n)}(?![\w-])", RegexOptions.CultureInvariant));

    // The log's non-blank lines without GitHub's echo of each step: "##[group]Run <action or command>" opens its with: and env:
    // lines, "##[endgroup]" closes them. An input's value is no error of the run: download-artifact's "digest-mismatch: error" is
    // its setting for a checksum mismatch, and was filed as the failure (tianwen #2095). Nor is what a test wrote: Microsoft.Testing.
    // Platform prints a test's captured output under an indented "Standard output" or "Error output" heading after its result, indented
    // until the next result, and that heading was filed as the failure (pilot #1217), as a passing test's "seed error 0.9 px" would be.
    private static List<string> Reported(string log)
    {
        var lines = new List<string>();
        var echo = false;
        var captured = false;
        foreach (var line in log.Split('\n').Select(Clean))
        {
            if (captured && (line.Length == 0 || char.IsWhiteSpace(line[0])))
            {
                continue;
            }
            captured = false;
            if (line.StartsWith("##[group]Run ", StringComparison.Ordinal))
            {
                echo = true;
            }
            else if (line.StartsWith("##[endgroup]", StringComparison.Ordinal))
            {
                echo = false;
            }
            else if (MtpOutputHeading().IsMatch(line))
            {
                captured = true;
            }
            else if (!echo && line.Trim().Length > 0)
            {
                lines.Add(line);
            }
        }
        return lines;
    }

    /// <summary>
    /// The log cut to about <paramref name="limit"/> characters for keeping, with what <see cref="Tests"/> reads in it: each failed test's
    /// report (its result line to the next result), as far as they fit half the limit, then as much of the log's end as fits the rest.
    /// Only the end was kept, and Microsoft.Testing.Platform prints a failed test where it ran, not at the end: a 15 MB log of three jobs
    /// lost its one failed test 13 MB before the last megabyte (pilot #1217). A log within the limit is kept whole.
    /// </summary>
    public static string Keep(string log, int limit)
    {
        if (log.Length <= limit)
        {
            return log;
        }
        var lines = log.Split('\n');
        var kept = new SortedSet<int>();
        var size = 0;
        for (var i = 0; i < lines.Length && size < limit / 2; i++)
        {
            if (!StartsAReport(Clean(lines[i])))
            {
                continue;
            }
            // The report runs to the next result of any outcome, kept so the report in hand ends there; a failed one starts its own.
            for (var j = i; j < lines.Length && j < i + ReportLines && size < limit / 2; j++)
            {
                var line = Clean(lines[j]);
                if (j > i && StartsAReport(line))
                {
                    break;
                }
                if (kept.Add(j))
                {
                    size += lines[j].Length + 1;
                }
                if (j > i && (OtherResult().IsMatch(line) || MtpOtherResult().IsMatch(line) || XunitSkip().IsMatch(line) || Summary().IsMatch(line)))
                {
                    break;
                }
            }
        }
        var start = lines.Length;
        for (var rest = limit - size; start > 0 && lines[start - 1].Length + 1 <= rest; start--)
        {
            rest -= lines[start - 1].Length + 1;
        }
        return string.Join('\n', kept.Where(i => i < start).Select(i => lines[i]).Concat(lines[start..]));
    }

    // The most lines of one failed test's report Keep keeps: a Shouldly diff of a big object is pages, and its message is cut anyway.
    private const int ReportLines = 80;

    private static bool StartsAReport(string line) =>
        XunitFail().IsMatch(line) || MtpFailed().IsMatch(line) || MtpCleanupFailed().IsMatch(line) || FailedLine().IsMatch(line);

    /// <summary>Whether the log's error is the compiler's or MSBuild's: a build the PR itself breaks, never a failure to look into.</summary>
    public static bool IsBuildError(string log) => log.Split('\n').Select(Clean).Any(l => BuildError().IsMatch(l));

    /// <summary>
    /// PIL987: every compiler or MSBuild error of <paramref name="log"/>, once each, as <c>error CS0103: the name does not exist</c> with its paths, numbers and
    /// shas taken out (<see cref="Normalise"/>), so the same error at another line of another checkout reads the same. Empty when the log has none.
    /// </summary>
    public static IReadOnlyList<string> BuildErrors(string log) =>
        [.. log.Split('\n').Select(Clean).Where(l => BuildError().IsMatch(l)).Select(l => BuildError().Match(l) is { } m ? Normalise(l[m.Index..]) : "").Where(t => t.Length > 0).Distinct(StringComparer.Ordinal)];

    /// <summary>A line with GitHub's log prefix (job, step, timestamp), ANSI colours (as ESC or gh's <c>^[</c>) and a trailing carriage return taken off.</summary>
    internal static string Clean(string raw)
    {
        var line = Ansi().Replace(raw.TrimEnd('\r'), "");
        var prefixed = LogPrefix().Match(line);
        if (prefixed.Success)
        {
            line = prefixed.Groups["rest"].Value;
        }
        return Stamp().Replace(line, "");
    }

    private static string Normalise(string line)
    {
        var text = line.Replace("##[error]", "", StringComparison.Ordinal);
        text = Paths().Replace(text, "");
        text = Shas().Replace(text, "");
        text = Numbers().Replace(text, "");
        return Space().Replace(text, " ").Trim();
    }

    [GeneratedRegex(@"^\[xUnit\.net [\d:.]+\]\s+(?<name>\S.*?)\s+\[FAIL\]\s*$")]
    private static partial Regex XunitFail();

    // "  Failed Ns.Class.Method [11 s]": "Failed" then a space and a name, ending in a duration, so a run's "Failed: 1" never matches.
    [GeneratedRegex(@"^\s*Failed\s+(?<name>\S.*?)\s+\[[^\]]*\]\s*$")]
    private static partial Regex FailedLine();

    // "  Passed Ns.Class.Method [4 ms]" or "  Skipped ...": a result of an outcome that is no failure.
    [GeneratedRegex(@"^\s*(?:Passed|Skipped)\s+(?<name>\S.*?)\s+\[[^\]]*\]\s*$")]
    private static partial Regex OtherResult();

    // Microsoft.Testing.Platform's duration: "(31ms)", "(1s 022ms)", "(3m 00s 001ms)".
    private const string MtpDuration = @"\(\d+(?:ms|h|m|s)(?: \d+(?:ms|h|m|s))*\)";

    // "failed Ns.Class.Method(dpi: 1) (3m 00s 001ms)", or "failed (canceled) ..." when a timeout ended it.
    [GeneratedRegex(@"^\s*failed(?: \([a-z ]+\))? (?<name>[^\s\[(].*?) " + MtpDuration + @"\s*$")]
    private static partial Regex MtpFailed();

    // "failed [Test Cleanup Failure (Ns.Class.Method(dpi: 1))]": the cleanup of a test that failed or ran out of time.
    [GeneratedRegex(@"^\s*failed \[Test (?:Class |Collection )?Cleanup Failure \((?<name>\S.*)\)\]\s*$")]
    private static partial Regex MtpCleanupFailed();

    // "passed Ns.Class.Method (13ms)" or "skipped Ns.Class.Method": a result that is no failure.
    [GeneratedRegex(@"^\s*(?:passed|skipped) \S")]
    private static partial Regex MtpOtherResult();

    // A result's lines that are not its message: the assembly it came from, a stack's seam.
    [GeneratedRegex(@"^(?:from \S.*\.dll \(|--- End of stack trace)")]
    private static partial Regex MtpNoise();

    [GeneratedRegex(@"^Xunit\.MicrosoftTestingPlatform\.XunitException:\s*")]
    private static partial Regex MtpException();

    [GeneratedRegex(@"^\[xUnit\.net [\d:.]+\]\s+(?<name>\S.*?)\s+\[SKIP\]\s*$")]
    private static partial Regex XunitSkip();

    [GeneratedRegex(@"^\[xUnit\.net [\d:.]+\]\s?")]
    private static partial Regex XunitPrefix();

    [GeneratedRegex(@"^\s*(?:(?:Failed|Passed)!\s+-|Test Run (?:Failed|Aborted)\.|Total tests:|Test run summary:|\S.*\.dll \(.*\) failed with )")]
    private static partial Regex Summary();

    // The prefix of gh run view --log-failed: "job<TAB>step<TAB>2026-11-05T10:00:00.1234567Z the line".
    [GeneratedRegex(@"^(?<job>[^\t\n]*)\t[^\t\n]*\t(?<rest>.*)$")]
    private static partial Regex LogPrefix();

    [GeneratedRegex(@"^﻿?\d{4}-\d\d-\d\dT[\d:.]+Z ?")]
    private static partial Regex Stamp();

    // An ANSI colour: ESC, or "^[" as gh run view prints the escape (its sanitizer writes control characters in caret notation), so a
    // coloured "^[[31mfailed^[[m Ns.Class.Method" read as no failed test at all (pilot #1217).
    [GeneratedRegex(@"(?:\x1B|\^\[)\[[0-9;]*[A-Za-z]")]
    private static partial Regex Ansi();

    // Microsoft.Testing.Platform's heading over a test's captured output.
    [GeneratedRegex(@"^\s+(?:Standard|Error) output\s*$")]
    private static partial Regex MtpOutputHeading();

    // The runner's line for a step that ended badly: it says that a step failed, never what failed.
    [GeneratedRegex(@"^(?:##\[error\])?Process completed with exit code -?\d+\.?\s*$")]
    private static partial Regex StepExit();

    [GeneratedRegex(@"##\[error\]|\berror\b|\bfatal\b|Unhandled exception|\bException\b", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorLine();

    [GeneratedRegex(@"\berror (?:CS|MSB|NETSDK|NU|FS|VB)\d+", RegexOptions.IgnoreCase)]
    private static partial Regex BuildError();

    [GeneratedRegex(@"[A-Za-z]:[\\/][^\s'""\)\]]*|(?<![\w:])/(?:[^\s/'""\)\]]+/)+[^\s'""\)\]]*")]
    private static partial Regex Paths();

    [GeneratedRegex(@"\b(?=[0-9a-f]*\d)[0-9a-f]{7,40}\b", RegexOptions.IgnoreCase)]
    private static partial Regex Shas();

    [GeneratedRegex(@"\b\d+(?:[.,:]\d+)*\b")]
    private static partial Regex Numbers();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    // A test's full name: identifiers joined by dots (a generic's arity and a nested class's plus sign allowed).
    [GeneratedRegex(@"^[A-Za-z_][\w`+]*(?:\.[A-Za-z_][\w`+]*)+$")]
    private static partial Regex DottedName();
}
