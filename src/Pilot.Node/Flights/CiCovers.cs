using System.Text.RegularExpressions;

namespace Pilot.Node.Flights;

/// <summary>
/// PIL987: whether CI covers a leg's check, read from the plane's workflows through <see cref="CiShape"/> and <see cref="CiTriggers"/>. It does when every
/// step of the check is a <c>dotnet build</c> or <c>dotnet test</c> of a project the repo's workflow also builds or tests, in a configuration the workflow
/// builds, and the run can be started: the flight's PR is open and the workflow runs on <c>pull_request</c>, or it takes <c>workflow_dispatch</c>.
/// </summary>
public static partial class CiCovers
{
    /// <summary>Why CI cannot run <paramref name="check"/> in <paramref name="plane"/>, or null when it covers it.</summary>
    /// <param name="check">The leg's check command, as the node runs it.</param>
    /// <param name="plane">The flight's worktree, where the check runs and where <c>.github/workflows</c> is read.</param>
    /// <param name="prOpen">Whether the flight's PR is open (CI then runs on the push by its own <c>pull_request</c> trigger).</param>
    /// <param name="baseBranch">The PR's base branch, which a <c>pull_request</c> filter names; null when not known.</param>
    public static string? WhyNot(string check, string plane, bool prOpen, string? baseBranch)
    {
        if (CiShape.StepsOf(plane) is not { } steps || steps.Workflow.Length == 0 || (steps.Build is null && steps.Tests.Count == 0))
        {
            return "the repo has no workflow that builds or tests";
        }
        if (CiShape.Mismatch(check, CiShape.Of(plane)) is not null)
        {
            return "the check builds in a configuration CI does not";
        }
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (steps.Build is { } build)
        {
            known.Add(Normalise(build.Folder, build.Target));
        }
        foreach (var test in steps.Tests)
        {
            var at = Normalise(test.Folder, test.Target);
            known.Add(at);
            tested.Add(at);
        }

        var folder = ".";
        var ran = 0;
        foreach (var raw in Separators().Split(check).Select(s => s.Trim()).Where(s => s.Length > 0))
        {
            if (Cd().Match(raw) is { Success: true } cd)
            {
                folder = Normalise(folder, cd.Groups[1].Value.Trim().Trim('\'', '"'));
                continue;
            }
            if (Dotnet().Match(raw) is not { Success: true } verb)
            {
                return $"the check's step `{raw}` is not a dotnet build or dotnet test, which are all CI runs";
            }
            var target = Normalise(folder, TargetOf(raw[(verb.Index + verb.Length)..]));
            var isTest = verb.Groups[1].Value == "test";
            if (isTest ? !tested.Contains(target) : !known.Contains(target))
            {
                return $"CI ({steps.Workflow}) does not {(isTest ? "test" : "build")} {Show(target)} the way the check does";
            }
            ran++;
        }
        if (ran == 0)
        {
            return "the check runs no dotnet build or dotnet test";
        }

        var workflow = ReadWorkflow(plane, steps.Workflow);
        if (workflow is null)
        {
            return $"{steps.Workflow} could not be read";
        }
        var triggers = CiTriggers.Read(workflow);
        if (triggers.Any(t => t.Event == "workflow_dispatch"))
        {
            return null;
        }
        return prOpen && triggers.FirstOrDefault(t => t.Event == "pull_request") is { } pull && CiTriggers.Passes(pull, baseBranch ?? "main")
            ? null
            : $"no run can be started: {(prOpen ? "the workflow does not run on this PR" : "no PR is open")} and {steps.Workflow} has no workflow_dispatch";
    }

    /// <summary>The name of the workflow file CI's build and tests are in, as <see cref="CiShape.StepsOf"/> finds it; null when there is none.</summary>
    public static string? WorkflowFile(string plane) => CiShape.StepsOf(plane) is { Workflow.Length: > 0 } steps ? steps.Workflow : null;

    /// <summary>
    /// How many jobs a run of the workflow has for a check's purposes: its top-level jobs but the beta ones (they run on a push to main only, never on a
    /// dispatch or a PR); at least 1. A rough count: the reservation is for the run's room, which the live count corrects once the run shows in it.
    /// </summary>
    public static int JobsOf(string plane, string file)
    {
        if (ReadWorkflow(plane, file) is not { } text)
        {
            return 1;
        }
        var inJobs = false;
        var count = 0;
        foreach (var line in text.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.Length > 0 && line[0] != ' ' && line[0] != '#')
            {
                inJobs = line.StartsWith("jobs:", StringComparison.Ordinal);
            }
            else if (inJobs && JobKey().Match(line) is { Success: true } job && !job.Groups[1].Value.StartsWith("beta", StringComparison.Ordinal))
            {
                count++;
            }
        }
        return Math.Max(1, count);
    }

    /// <summary>The workflow's <c>name:</c> (what a run lists as its name), or the file name when it has none.</summary>
    public static string WorkflowName(string plane, string file) =>
        ReadWorkflow(plane, file) is { } text && NameLine().Match(text) is { Success: true } m ? m.Groups[1].Value.Trim().Trim('\'', '"') : file;

    private static string? ReadWorkflow(string plane, string file)
    {
        try
        {
            return File.ReadAllText(Path.Combine(plane, ".github", "workflows", file));
        }
        catch (IOException)
        {
            return null;
        }
    }

    // The first word after the verb that is not a switch: the project, solution or folder.
    private static string TargetOf(string rest) =>
        rest.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(w => w[0] != '-')?.Trim('\'', '"') ?? ".";

    private static string Show(string target) => target == "." ? "the repo root" : target;

    // A folder (relative to the repo root, / separated) joined with a target, dots resolved; "." is the root.
    private static string Normalise(string folder, string? target)
    {
        var parts = new List<string>();
        foreach (var part in $"{folder}/{target}".Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
            }
            else if (part != ".")
            {
                parts.Add(part);
            }
        }
        return parts.Count == 0 ? "." : string.Join('/', parts);
    }

    [GeneratedRegex(@"&&|;")]
    private static partial Regex Separators();

    [GeneratedRegex(@"^cd\s+(.+)$")]
    private static partial Regex Cd();

    [GeneratedRegex(@"^dotnet\s+(build|test)\b")]
    private static partial Regex Dotnet();

    [GeneratedRegex(@"^  ([A-Za-z0-9_-]+):\s*$")]
    private static partial Regex JobKey();

    [GeneratedRegex(@"^name:\s*(.+)$", RegexOptions.Multiline)]
    private static partial Regex NameLine();
}
