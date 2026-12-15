using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// <c>pilot test</c> and <c>pilot build</c> (pilot #265): from a folder in a flight's plane the node composes the repo's own CI test and
/// build command (CI's projects, folder and configuration, read by <see cref="CiShape.StepsOf"/>) and hands each to
/// <see cref="JobRunner.Run"/> as a run job of the same owner, so every job rule holds (the queue, the logger and blame-hang flags,
/// <c>--fail-fast</c>, <c>Category!=Slow</c> on a whole suite, the empty-filter check) and a worker writes no dotnet line, no
/// filter quoting and no <c>cd</c>. Always a job, never inline: the test guard refuses <c>dotnet test</c> in a session's own shell.
/// </summary>
public sealed class PlaneVerbs(NodeState state, JobRunner jobs)
{
    // A word holding one of these is a VSTest expression and is taken as written; any other is a bare name.
    private static readonly char[] ExpressionChars = ['=', '~', '!', '|', '&'];

    /// <summary>Runs <c>plane-test</c> or <c>plane-build</c>: <c>args</c> are the caller's folder, then the verb's own words.</summary>
    public CommandResult Run(CommandRequest command)
    {
        var args = command.Args ?? [];
        if (args.Length == 0)
        {
            return state.Complete(command, $"{command.Verb} takes the caller's folder");
        }
        var cwd = Path.GetFullPath(args[0]);
        var flight = FlightOf(cwd);
        if (flight is null)
        {
            var verb = command.Verb == Verbs.PlaneTest ? "test" : "build";
            return state.Complete(command, $"{cwd} is in no flight's plane, so there is no CI of its own to compose pilot {verb} from. Outside a plane the way is: pilot run -- <command>");
        }
        var plane = Path.GetFullPath(flight.Worktree);
        var ci = CiShape.StepsOf(plane);
        return command.Verb == Verbs.PlaneTest ? Test(command, [.. args.Skip(1)], plane, ci) : Build(command, [.. args.Skip(1)], plane, ci);
    }

    private FlightRow? FlightOf(string cwd) => FlightAt(state, cwd);

    /// <summary>The flight, not landed, whose plane holds the folder <paramref name="cwd"/>; null for a folder in no plane.</summary>
    internal static FlightRow? FlightAt(NodeState state, string cwd)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        static string Slashed(string path) => Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar;
        var here = Slashed(cwd);
        return state.Flights().Where(f => f.State != FlightState.Landed && f.Worktree is { Length: > 0 })
            .FirstOrDefault(f => here.StartsWith(Slashed(Path.GetFullPath(f.Worktree)), comparison));
    }

    private CommandResult Test(CommandRequest command, string[] args, string plane, CiShape.Steps? ci)
    {
        var failFast = false;
        string? wholeSuite = null;
        List<string> names = [];
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == Verbs.FailFastArg)
            {
                failFast = true;
            }
            else if (args[i] == Verbs.WholeSuiteArg && i + 1 < args.Length)
            {
                wholeSuite = args[++i];
            }
            else
            {
                names.Add(args[i]);
            }
        }
        if (ci is null || ci.Tests.Count == 0)
        {
            return state.Complete(command, $"the CI of this repo names no dotnet test{(ci is null ? " (it has no workflow)" : $" ({ci.Workflow})")}, so there is no test command to compose. The way is: pilot run -- <command>");
        }
        if (names.Count == 0 && wholeSuite is not { Length: > 0 })
        {
            return state.Complete(command, $"pilot test with no name runs every test of {string.Join(" and ", ci.Tests.Select(t => t.Target ?? t.Folder))}, which is CI's job on the PR. " +
                "Name the tests: pilot test <ClassName>... (a bare name matches by FullyQualifiedName~), or, where the leg was planned with whole-suite=<why>, pilot test --whole-suite \"<why>\"");
        }

        // A Microsoft.Testing.Platform repo (global.json or dotnet.config) refuses --filter: its tests are named with --filter-class, and CI's project with --project.
        var platformSteps = ci.Tests.Where(t => TestRunner.IsPlatform(Path.GetFullPath(Path.Combine(plane, t.Folder)))).ToList();
        if (platformSteps.Count > 0)
        {
            var expression = names.FirstOrDefault(n => n.IndexOfAny(ExpressionChars) >= 0);
            if (expression is not null)
            {
                return state.Complete(command, $"{string.Join(" and ", platformSteps.Select(t => t.Target ?? t.Folder))} runs {TestRunner.PlatformName}, whose filters are not VSTest's expressions, so {expression} cannot be composed. " +
                    $"Name the classes: pilot test <ClassName>..., or run it your own way: pilot run -- dotnet test --project <project> {TestFilters.Method} <Method>");
            }
        }

        var planned = new List<(CiShape.Step Step, string? Filter)>();
        if (names.Count == 0)
        {
            planned.AddRange(ci.Tests.Select(t => (t, (string?)null)));
        }
        else
        {
            var projects = ci.Tests.Select(t => (Step: t, Project: Load(plane, t))).ToList();
            var matchedIn = new Dictionary<int, List<string>>();
            foreach (var name in names)
            {
                var terms = name.IndexOfAny(ExpressionChars) >= 0
                    ? FilterTerms.Expression(name)
                    : [new FilterTerms.Term($"FullyQualifiedName~{name}", "fullyqualifiedname", "~", name)];
                var hit = false;
                for (var p = 0; p < projects.Count; p++)
                {
                    // An expression with no name term (Category=Slow, say) cannot be read from the sources: it goes to every project, unchecked.
                    var matches = terms.Count == 0 || (projects[p].Project is { } project && terms.Any(t => FilterTerms.Matches(t, project)));
                    if (matches)
                    {
                        hit = true;
                        if (!matchedIn.TryGetValue(p, out var list))
                        {
                            matchedIn[p] = list = [];
                        }
                        list.Add(name);
                    }
                }
                if (!hit)
                {
                    return state.Complete(command, $"no test matches {name} in {string.Join(", ", ci.Tests.Select(t => t.Target ?? t.Folder))} (CI's test projects, {ci.Workflow}). " +
                        "Check the spelling, or run it your own way: pilot run -- <command>");
                }
            }
            foreach (var (index, matched) in matchedIn.OrderBy(m => m.Key))
            {
                planned.Add((projects[index].Step, string.Join('|', matched.Select(FilterWord))));
            }
        }

        var ids = new List<string>();
        foreach (var (step, filter) in planned)
        {
            var platform = platformSteps.Contains(step);
            List<string> words = ["dotnet", "test"];
            if (step.Target is { } target)
            {
                var solution = target.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || target.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);
                words.AddRange(platform ? [solution ? "--solution" : "--project", target] : [target]);
            }
            words.AddRange(["-c", ci.Configuration]);
            if (filter is not null && platform)
            {
                // The names the step matched, as the platform spells a class: any namespace, that class name.
                words.Add(TestFilters.Class);
                words.AddRange(filter.Split('|').Select(f => f.StartsWith("FullyQualifiedName~", StringComparison.Ordinal) ? f["FullyQualifiedName~".Length..] : f)
                    .Select(n => n.Contains('.') ? n : "*." + n));
            }
            else if (filter is not null)
            {
                words.AddRange([TestFilters.VsTest, filter]);
            }
            var result = Queue(command, plane, step.Folder, failFast, wholeSuite, words);
            if (result is not { Ok: true, Made: { } id })
            {
                return result;
            }
            ids.Add(id);
        }
        return state.Complete(command, null, way: Verbs.PlaneJobsWay + string.Join(' ', ids), made: ids[0]);
    }

    private CommandResult Build(CommandRequest command, string[] args, string plane, CiShape.Steps? ci)
    {
        if (ci?.Build is not { } build)
        {
            return state.Complete(command, $"the CI of this repo names no dotnet build{(ci is null ? " (it has no workflow)" : $" ({ci.Workflow})")}, so there is no build command to compose. The way is: pilot run -- <command>");
        }
        var folder = Path.GetFullPath(Path.Combine(plane, build.Folder));
        string? target = build.Target;
        if (args.Length > 0 && args[0].Length > 0)
        {
            var resolved = Path.GetFullPath(args[0], folder);
            if (!Inside(plane, resolved))
            {
                resolved = Path.GetFullPath(args[0], plane);
            }
            if (!Inside(plane, resolved))
            {
                return state.Complete(command, $"{args[0]} is outside the plane ({plane}): pilot build builds a project of this plane only");
            }
            target = Path.GetRelativePath(folder, resolved).Replace('\\', '/');
        }
        List<string> words = ["dotnet", "build", .. target is { } t ? new[] { t } : [], "-c", ci.Configuration];
        var result = Queue(command, plane, build.Folder, false, null, words);
        return result is { Ok: true, Made: { } id } ? state.Complete(command, null, way: Verbs.PlaneJobsWay + id, made: id) : result;
    }

    // One run job of the caller's owner, in the CI folder of the plane: the same Run every `pilot run` goes through.
    private CommandResult Queue(CommandRequest command, string plane, string folder, bool failFast, string? wholeSuite, List<string> words) =>
        jobs.Run(command with
        {
            Verb = Verbs.Run,
            RequestId = null,
            Args =
            [
                .. failFast ? new[] { Verbs.FailFastArg } : [],
                .. wholeSuite is { Length: > 0 } ? new[] { Verbs.WholeSuiteArg, wholeSuite } : [],
                Path.GetFullPath(Path.Combine(plane, folder)), "0", .. words,
            ],
        });

    private static string FilterWord(string word) => word.IndexOfAny(ExpressionChars) >= 0 ? word : $"FullyQualifiedName~{word}";

    internal static bool Inside(string plane, string path) =>
        (Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar).StartsWith(Path.TrimEndingDirectorySeparator(plane) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static FilterTerms.Project? Load(string plane, CiShape.Step step)
    {
        var at = Path.GetFullPath(Path.Combine(plane, step.Folder, step.Target ?? ""));
        var folder = File.Exists(at) ? Path.GetDirectoryName(at) ?? at : at;
        return Directory.Exists(folder) && Inside(plane, folder) ? FilterTerms.Load([folder], plane) : null;
    }
}
