using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A leg's check fits its change: it filters a <c>dotnet test</c> to the test classes the change touches, and leaves the whole
/// suite to CI on the PR. A check that ran every test of a project made each leg (and each go-around) pay for the whole
/// suite, and one unrelated failure in it failed a leg that had broken nothing. <c>leg plan</c> refuses such a check and
/// suggests the filter from the files the flight changed.
/// </summary>
public static class CheckScope
{
    /// <summary>The key of the plan-leg argument that says why a leg's check runs the whole suite.</summary>
    public const string WholeSuiteKey = "whole-suite";

    /// <summary>What a leg planned with <see cref="WholeSuiteKey"/> and a check that runs a whole suite says in its done-when; a run by its sessions may then take the whole suite.</summary>
    public const string WholeSuiteMark = "The check runs the whole suite on purpose: ";

    /// <summary>
    /// The same for a leg whose check stays filtered, or that has none (#2143): only the runs its own sessions ask for may take
    /// the whole suite.
    /// </summary>
    public const string LegRunsMark = "The leg's own runs may take the whole suite: ";

    private static readonly string[] Marks = [WholeSuiteMark, LegRunsMark, CiShape.DiffersMark, FilterTerms.NewTestsMark];

    /// <summary>The reason a done-when gives for a whole suite, under <see cref="WholeSuiteMark"/> or <see cref="LegRunsMark"/>, or null.</summary>
    public static string? WholeSuiteReason(string? doneWhen) => ReasonAfter(doneWhen, WholeSuiteMark) ?? ReasonAfter(doneWhen, LegRunsMark);

    /// <summary>Whether a step's text names the option that runs a whole suite.</summary>
    public static bool NamesWholeSuite(string step) => step.Contains(Verbs.WholeSuiteArg, StringComparison.Ordinal);

    /// <summary>
    /// Whether <paramref name="leg"/>'s sessions may run the whole suite: its done-when carries either mark, or a checklist step
    /// names the option. The step counts because plan-leg is the only thing that writes a leg's steps (a tick only sets one done),
    /// so the worker cannot give itself the suite. It is not always a planner's decision to run one: a review-notes leg's steps
    /// are the reviewer's notes, which may only mention the option, so the reason the node gives that leg says to run a suite
    /// only if a note asks for the run. A leg stored before plan-leg refused such a step without a reason is let through this way
    /// (#2143).
    /// </summary>
    public static bool MayRunWholeSuite(LegRow leg) =>
        leg.DoneWhen.Contains(WholeSuiteMark, StringComparison.Ordinal)
        || leg.DoneWhen.Contains(LegRunsMark, StringComparison.Ordinal)
        || leg.Checklist.Any(i => NamesWholeSuite(i.Text));

    /// <summary>
    /// The reason a done-when gives after <paramref name="mark"/> (<see cref="WholeSuiteMark"/>, <see cref="LegRunsMark"/> or <see cref="CiShape.DiffersMark"/>),
    /// to the next mark of another reason (plan-leg starts each on its own line) or the end, or null when the mark is absent or says nothing. A review-notes leg carries the source leg's reasons on.
    /// </summary>
    public static string? ReasonAfter(string? doneWhen, string mark)
    {
        if (string.IsNullOrEmpty(doneWhen))
        {
            return null;
        }
        var at = doneWhen.IndexOf(mark, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }
        var rest = doneWhen[(at + mark.Length)..];
        var end = Marks.Where(m => m != mark).Select(m => rest.IndexOf("\n" + m, StringComparison.Ordinal)).Where(i => i >= 0).DefaultIfEmpty(-1).Min();
        var reason = (end < 0 ? rest : rest[..end]).Trim();
        return reason.Length == 0 ? null : reason;
    }

    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { ".git", "bin", "obj", "node_modules" };

    /// <summary>
    /// The first <c>dotnet test</c> segment of a check that has no test filter (so runs every test of what it names), or null
    /// when every one is filtered or the check runs none.
    /// </summary>
    public static string? WholeSuite(string check)
    {
        foreach (var segment in CheckPaths.Segments(check))
        {
            var tokens = CheckPaths.Tokenize(segment);
            var start = tokens.Count > 0 && tokens[0].Value == "&" ? 1 : 0;
            if (tokens.Count < start + 2
                || !Path.GetFileNameWithoutExtension(tokens[start].Value).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
                || !tokens[start + 1].Value.Equals("test", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var words = tokens.Skip(start + 2).TakeWhile(t => t.Value != "--").Select(t => t.Value).ToList();
            var filtered = TestFilters.Any(words);
            var help = words.Any(w => w is "-h" or "--help" or "-?");
            if (!filtered && !help)
            {
                return segment.Trim();
            }
        }
        return null;
    }

    /// <summary>
    /// A filter over the test classes of the changed files (repo-relative paths): a changed <c>Foo.cs</c> gives <c>FooTests</c>
    /// when that test class exists in the plane, a changed test file is its own class (<c>FooTests.cs</c> gives
    /// <c>FooTests</c>), and a partial's <c>Foo.Bar.cs</c> also tries <c>FooTests</c>. Null when no class is found.
    /// </summary>
    public static string? Suggest(IEnumerable<string> changed, string plane)
    {
        var tests = TestFiles(plane);
        var classes = new SortedSet<string>(StringComparer.Ordinal);
        // The file-to-class rule is UnrelatedFailures'; here only the classes the plane has are kept.
        foreach (var name in changed.SelectMany(UnrelatedFailures.TestClassesOf).Where(tests.Contains))
        {
            classes.Add(name);
        }
        return classes.Count == 0 ? null : $"'{string.Join('|', classes.Select(c => "FullyQualifiedName~" + c))}'";
    }

    /// <summary>
    /// <paramref name="check"/> with <c>--filter</c> <paramref name="suggestion"/> added to each <c>dotnet test</c> segment that has no
    /// test filter of any kind (a filtered segment, and a Microsoft.Testing.Platform one carrying its own filter options, stay as they are).
    /// A bare <c>--</c> tail stays after the filter.
    /// </summary>
    public static string Narrow(string check, string suggestion)
    {
        var result = new System.Text.StringBuilder();
        var cursor = 0;
        foreach (var segment in CheckPaths.Segments(check))
        {
            var at = check.IndexOf(segment, cursor, StringComparison.Ordinal);
            if (at < 0)
            {
                return check;
            }
            result.Append(check, cursor, at - cursor);
            var body = segment.TrimEnd();
            result.Append(WholeSuite(segment) is null ? segment : TestFilters.Append(body, $"--filter {suggestion}") + segment[body.Length..]);
            cursor = at + segment.Length;
        }
        return result.Append(check, cursor, check.Length - cursor).ToString();
    }

    /// <summary>The refusal for a check that runs a whole suite: what it is, the suggested filter and where the suite runs.</summary>
    public static string Refusal(string segment, string? suggestion)
    {
        var how = suggestion is null
            ? "name the test classes the leg touches, as in --filter 'FullyQualifiedName~FooTests'"
            : $"filter it to the classes the flight touches: add --filter {suggestion}";
        return $"the check `{segment}` runs a whole test project or solution with no filter (no --filter, and no --filter-class or its siblings for a Microsoft.Testing.Platform runner), and the whole suite is CI's, on the PR: " +
            $"a leg's check runs the tests of what it changes. {how[..1].ToUpperInvariant()}{how[1..]}. " +
            $"If this leg really needs the whole suite, say why with {WholeSuiteKey}=<why> (--whole-suite \"<why>\")";
    }

    /// <summary>The refusal for a step that names the option on a leg not given the whole suite: its worker's run would be refused.</summary>
    public static string StepRefusal(string step) =>
        $"the step `{step}` names {Verbs.WholeSuiteArg}, but the leg is not given the whole suite, so the node would refuse the worker's run and the step could not be done. " +
        $"Add {WholeSuiteKey}=<why> ({Verbs.WholeSuiteArg} \"<why>\") to the leg plan: the check stays as given, and only the leg's own runs may then take the whole suite. " +
        "A step that only mentions the option, without running a suite, can be reworded";

    private static HashSet<string> TestFiles(string plane)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(plane))
        {
            return found;
        }
        var queue = new Queue<string>();
        queue.Enqueue(plane);
        while (queue.Count > 0)
        {
            var folder = queue.Dequeue();
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
                {
                    var name = Path.GetFileName(entry);
                    if (Directory.Exists(entry))
                    {
                        if (!Skipped.Contains(name) && !name.StartsWith('.'))
                        {
                            queue.Enqueue(entry);
                        }
                    }
                    else if (name.EndsWith("Tests.cs", StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add(name[..^3]);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return found;
    }
}
