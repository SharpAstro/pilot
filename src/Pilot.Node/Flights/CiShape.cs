using System.Text.RegularExpressions;

namespace Pilot.Node.Flights;

/// <summary>
/// How a repo's CI builds, read from its <c>.github/workflows/*.yml</c> as plain text (no YAML dependency), so a leg's check
/// can build the same way. A Debug build on a worktree failed for a reason CI never meets (SDL144: DIR.Lib's
/// <c>#if DEBUG</c> Diagnostics, which the Release package never carries), and the leg looked broken when it was not.
/// </summary>
public static partial class CiShape
{
    /// <summary>What a leg planned with ci-differs says in its done-when; plan-leg writes it and a review-notes leg reads it back.</summary>
    public const string DiffersMark = "The check differs from CI on purpose: ";

    /// <summary>
    /// The configuration CI's main build uses and the workflow that says so, and every configuration CI builds (the main one
    /// included), which a check may use as well: tianwen builds Release throughout but for one Debug-only job.
    /// </summary>
    public sealed record Build(string Configuration, string Workflow, IReadOnlyList<string>? Builds = null)
    {
        /// <summary>Every configuration CI builds.</summary>
        public IReadOnlyList<string> All => Builds ?? [Configuration];

        /// <summary>Whether CI builds <paramref name="configuration"/>.</summary>
        public bool BuildsConfiguration(string configuration) => All.Contains(configuration, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// How the plane's workflows build: every configuration a <c>dotnet build</c>/<c>dotnet test</c> runs with (the
    /// <c>-c</c>/<c>--configuration</c> it names, a <c>$VAR</c>, <c>${VAR}</c> or <c>${{ env.VAR }}</c> resolved from the
    /// workflow's own <c>VAR: value</c> lines). The main one, which the briefs name, is Release when CI builds Release at all
    /// (a Release package is what consumers get), else the one used most. Null when there is no workflow or none names one.
    /// </summary>
    public static Build? Of(string plane)
    {
        var folder = Path.Combine(plane, ".github", "workflows");
        if (!Directory.Exists(folder))
        {
            return null;
        }

        var found = new Dictionary<string, (string Configuration, string Workflow, int Uses)>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder).Where(f => f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines(file);
            }
            catch (IOException)
            {
                continue;
            }

            var vars = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in lines)
            {
                if (EnvLine().Match(line) is { Success: true } env && !vars.ContainsKey(env.Groups[1].Value))
                {
                    vars[env.Groups[1].Value] = env.Groups[2].Value.Trim().Trim('\'', '"');
                }
            }

            foreach (var line in lines.Where(l => !l.TrimStart().StartsWith('#')))
            {
                foreach (var segment in Invocations(line))
                {
                    if (ConfigurationOf(segment) is { } raw && Resolve(raw, vars) is { } configuration)
                    {
                        found[configuration] = found.TryGetValue(configuration, out var seen)
                            ? seen with { Uses = seen.Uses + 1 }
                            : (configuration, Path.GetFileName(file), 1);
                    }
                }
            }
        }

        if (found.Count == 0)
        {
            return null;
        }

        var main = found.Values.FirstOrDefault(f => f.Configuration.Equals("Release", StringComparison.OrdinalIgnoreCase));
        if (main.Configuration is null)
        {
            main = found.Values.MaxBy(f => f.Uses);
        }
        return new Build(main.Configuration, main.Workflow, [.. found.Values.Select(f => f.Configuration)]);
    }

    /// <summary>
    /// The refusal for a check that builds or tests under a configuration CI never builds, or with none, or null when it
    /// matches (or CI's is not known). Every <c>dotnet build</c>/<c>dotnet test</c> in the line is held to it, so a bare one,
    /// which builds Debug, is refused too, even where CI has a Debug job of its own.
    /// </summary>
    public static string? Mismatch(string check, Build? ci)
    {
        if (ci is null)
        {
            return null;
        }
        foreach (var segment in Invocations(check))
        {
            var used = ConfigurationOf(segment);
            if (used is null || !ci.BuildsConfiguration(used))
            {
                var also = ci.All.Where(c => !c.Equals(ci.Configuration, StringComparison.OrdinalIgnoreCase)).ToArray();
                return $"the check `{segment.Trim()}` builds {(used is null ? "Debug (no -c)" : used)}, but CI ({ci.Workflow}) builds {ci.Configuration}{(also.Length > 0 ? $" (and {string.Join(", ", also)})" : "")}: " +
                    $"a worktree build that CI never runs can fail for reasons that are not the leg's. Add `-c {ci.Configuration}`, or say why the check " +
                    $"cannot match CI with ci-differs=<why> (--ci-differs \"<why>\")";
            }
        }
        return null;
    }

    /// <summary>One <c>dotnet build</c> or <c>dotnet test</c> target of CI and the folder (relative to the repo root, <c>/</c> separated, <c>.</c> for the root) its step runs in.</summary>
    /// <param name="ByProject">Whether CI names the target as <c>--project</c> (Microsoft.Testing.Platform's spelling) and not as a first word.</param>
    public sealed record Step(string? Target, string Folder, bool ByProject = false);

    /// <summary>What CI builds and tests: the configuration, the build target CI's main build names, and each test target once (pilot #265).</summary>
    public sealed record Steps(string Configuration, Step? Build, IReadOnlyList<Step> Tests, string Workflow);

    /// <summary>
    /// The <c>dotnet build</c> and <c>dotnet test</c> targets of the plane's workflows, read as plain text beside <see cref="Of"/>: each step's
    /// folder is its own <c>working-directory</c>, else the job's <c>defaults: run: working-directory</c>, else the workflow's, else the
    /// repo root. A target CI runs more than once (a matrix rerun line) counts once. The main build is the one of a solution
    /// (<c>.sln</c>/<c>.slnx</c>) when CI builds one, else the first. Null when no workflow exists; <see cref="Steps.Build"/> is null and
    /// <see cref="Steps.Tests"/> empty where CI names none.
    /// </summary>
    public static Steps? StepsOf(string plane)
    {
        var folder = Path.Combine(plane, ".github", "workflows");
        if (!Directory.Exists(folder))
        {
            return null;
        }
        var builds = new List<Step>();
        var tests = new List<Step>();
        string? workflow = null;
        foreach (var file in Directory.EnumerateFiles(folder).Where(f => f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines(file);
            }
            catch (IOException)
            {
                continue;
            }
            var (before, beforeTests) = (builds.Count, tests.Count);
            Scan(lines, builds, tests);
            if (workflow is null && (builds.Count > before || tests.Count > beforeTests))
            {
                workflow = Path.GetFileName(file);
            }
        }
        var main = builds.FirstOrDefault(b => b.Target is { } t && (t.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || t.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))) ?? builds.FirstOrDefault();
        var ci = Of(plane);
        return new Steps(ci?.Configuration ?? "Release", main, tests, workflow ?? ci?.Workflow ?? "");
    }

    private static void Scan(string[] lines, List<Step> builds, List<Step> tests)
    {
        string globalWd = ".", jobWd = "";
        bool inJobs = false, inSteps = false;
        var stepIndent = -1;
        var block = new List<string>();

        void Flush()
        {
            if (block.Count == 0)
            {
                return;
            }
            var wd = block.Select(l => WorkingDirectory().Match(l)).FirstOrDefault(m => m.Success)?.Groups[1].Value.Trim().Trim('\'', '"');
            var at = wd is { Length: > 0 } && !wd.Contains('$') ? wd : jobWd.Length > 0 ? jobWd : globalWd;
            at = at.Replace('\\', '/').Trim('/');
            if (at.Length == 0)
            {
                at = ".";
            }
            foreach (var line in block.Where(l => !l.TrimStart().StartsWith('#')))
            {
                foreach (var segment in Invocations(line))
                {
                    var step = new Step(TargetOf(segment), at, ByProject: ProjectOf(segment) is not null);
                    var list = Dotnet().Match(segment).Groups[1].Value == "build" ? builds : tests;
                    if (!list.Contains(step))
                    {
                        list.Add(step);
                    }
                }
            }
            block.Clear();
        }

        foreach (var raw in lines)
        {
            var t = raw.Trim();
            if (t.Length == 0 || t.StartsWith('#'))
            {
                continue;
            }
            var indent = raw.Length - raw.TrimStart().Length;
            if (indent == 0)
            {
                Flush();
                inJobs = t == "jobs:";
                inSteps = false;
                jobWd = "";
                continue;
            }
            var key = !t.StartsWith("- ", StringComparison.Ordinal) && t.EndsWith(':');
            if (inJobs && indent == 2 && key)
            {
                Flush();
                jobWd = "";
                inSteps = false;
                continue;
            }
            if (inJobs && indent == 4 && key)
            {
                Flush();
                inSteps = t == "steps:";
                stepIndent = -1;
                continue;
            }
            if (inSteps)
            {
                if (stepIndent < 0 && t.StartsWith("- ", StringComparison.Ordinal))
                {
                    stepIndent = indent;
                }
                if (t.StartsWith("- ", StringComparison.Ordinal) && indent == stepIndent)
                {
                    Flush();
                }
                block.Add(raw);
            }
            else if (WorkingDirectory().Match(raw) is { Success: true } m)
            {
                var value = m.Groups[1].Value.Trim().Trim('\'', '"');
                if (!value.Contains('$'))
                {
                    if (inJobs)
                    {
                        jobWd = value;
                    }
                    else
                    {
                        globalWd = value;
                    }
                }
            }
        }
        Flush();
    }

    /// <summary>The first word after <c>dotnet build|test</c> when it is not a switch: the project, solution or folder the step targets.</summary>
    private static string? TargetOf(string segment)
    {
        var m = Dotnet().Match(segment);
        var rest = segment[(m.Index + m.Length)..].TrimStart();
        var word = rest.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim('\'', '"');
        return word is { Length: > 0 } && word[0] != '-' && !word.Contains('$') ? word : ProjectOf(segment);
    }

    /// <summary>The value of <c>--project</c> or <c>--solution</c> (as <c>--project x</c> or <c>--project=x</c>) in a <c>dotnet test</c> segment: the target Microsoft.Testing.Platform's CI names.</summary>
    private static string? ProjectOf(string segment)
    {
        var words = segment.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var name = TestFilters.NameOf(words[i]);
            if (!TestFilters.PlatformTargets.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }
            var value = words[i].Contains('=') ? words[i][(words[i].IndexOf('=') + 1)..] : i + 1 < words.Length ? words[i + 1] : "";
            value = value.Trim('\'', '"');
            return value.Length > 0 && value[0] != '-' && !value.Contains('$') ? value : null;
        }
        return null;
    }

    /// <summary>The text of each <c>dotnet build</c>/<c>dotnet test</c> in a line, up to the next <c>&amp;&amp;</c>, <c>||</c> or <c>;</c>.</summary>
    private static IEnumerable<string> Invocations(string line)
    {
        foreach (var part in Separators().Split(line))
        {
            if (Dotnet().Match(part) is { Success: true } m)
            {
                yield return part[m.Index..];
            }
        }
    }

    private static string? ConfigurationOf(string segment) =>
        Configuration().Match(segment) is { Success: true } m ? (m.Groups[1].Success ? m.Groups[1] : m.Groups[2]).Value.Trim('\'', '"') : null;

    /// <summary>A configuration as written, or its value from the workflow's variables; null when it is some other expression.</summary>
    private static string? Resolve(string raw, Dictionary<string, string> vars)
    {
        var variable = Variable().Match(raw);
        if (!variable.Success)
        {
            return raw.Contains('$') ? null : raw;
        }
        var name = variable.Groups[1].Success ? variable.Groups[1].Value : variable.Groups[2].Success ? variable.Groups[2].Value : variable.Groups[3].Value;
        return vars.TryGetValue(name, out var value) && !value.Contains('$') ? value : null;
    }

    [GeneratedRegex(@"^\s*([A-Za-z_][A-Za-z0-9_]*):\s+(\S[^#]*)$")]
    private static partial Regex EnvLine();

    [GeneratedRegex(@"working-directory:\s*(\S[^#]*)")]
    private static partial Regex WorkingDirectory();

    [GeneratedRegex(@"&&|\|\||;")]
    private static partial Regex Separators();

    [GeneratedRegex(@"\bdotnet\s+(build|test)\b")]
    private static partial Regex Dotnet();

    [GeneratedRegex(@"(?:(?<![\w-])-c|--configuration)[\s=:]+(\S+)|-(?:p|property):Configuration=(\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex Configuration();

    [GeneratedRegex(@"^(?:\$\{\{\s*env\.(\w+)\s*\}\}|\$\{(\w+)\}|\$(\w+))$")]
    private static partial Regex Variable();
}
