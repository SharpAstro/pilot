using System.Text;
using System.Text.RegularExpressions;

namespace Pilot.Node.Flights;

/// <summary>
/// Whether a repo's CI publishes its packages on a push to its main branch, read from its <c>.github/workflows/*.yml</c> as
/// plain text (no YAML dependency), as <see cref="CiShape"/> reads the build. Only such a repo releases something when a
/// flight lands: a project that is packable by default (<c>pilot</c>'s contracts) is no release when its CI ships no package,
/// and a repo that publishes on a <c>v*</c> tag releases on the tag, not on the land.
/// </summary>
public static partial class PublishShape
{
    /// <summary>
    /// The workflow that pushes packages on a push to a branch, as GitHub names its runs (its <c>name:</c>, or its path
    /// when it has none): the first of <paramref name="workflows"/> (path and text) with a <c>nuget push</c> step in a job that
    /// a tag alone does not gate, and a <c>push</c> trigger that is not tags only. Null when none is.
    /// </summary>
    public static string? PushPublisher(IEnumerable<(string Path, string Text)> workflows) => PushPublisherOf(workflows)?.Name;

    /// <summary>The workflow <see cref="PushPublisher"/> names, with its text: what it packs is read from it (<see cref="Packs"/>).</summary>
    public static (string Name, string Text)? PushPublisherOf(IEnumerable<(string Path, string Text)> workflows)
    {
        foreach (var (path, text) in workflows.OrderBy(w => w.Path, StringComparer.Ordinal))
        {
            var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
            if (PushesOnBranch(lines) && PushStep(lines) is { } step && !TagOnly(lines, step))
            {
                return (Name(lines) ?? path, text);
            }
        }
        return null;
    }

    /// <summary>
    /// What a publish workflow's own steps pack (pilot #1544): every packable project when a <c>dotnet pack</c> (or an MSBuild
    /// <c>Pack</c> target) names no project, or a build sets <c>GeneratePackageOnBuild=true</c>; the projects a pack names by
    /// their project file. A workflow with neither packs nothing itself: its packages are the projects that set
    /// <c>GeneratePackageOnBuild</c>, as most of the org's repos have it (tianwen's eight projects that set nothing were counted
    /// as released, and a flight waited for packages that were never pushed).
    /// </summary>
    public static PackSteps Packs(string text)
    {
        var any = false;
        var all = false;
        var projects = new List<string>();
        var each = new List<PackedStep>();
        foreach (var line in Commands(text))
        {
            if (OnBuild().IsMatch(line))
            {
                any = all = true;
            }
            if (PackStep().Match(line) is not { Success: true } pack)
            {
                continue;
            }
            any = true;
            var named = ProjectFile().Matches(line[pack.Index..]).Select(m => m.Value).ToArray();
            if (named.Length == 0)
            {
                all = true;
            }
            projects.AddRange(named);
            each.Add(new PackedStep(named, SetsTrue(line[pack.Index..])));
        }
        return new PackSteps(any, all, projects, each);
    }

    // The properties a command line sets to true: -p:, /p:, -property: or --property:, as MSBuild reads them (any case,
    // several in one switch split by ; or ,).
    private static string[] SetsTrue(string line) =>
    [.. SetSwitch().Matches(line)
        .SelectMany(m => m.Groups[1].Value.Split([';', ','], StringSplitOptions.RemoveEmptyEntries))
        .Select(pair => pair.Split('=', 2))
        .Where(kv => kv.Length == 2 && kv[1].Trim('\'', '"').Equals("true", StringComparison.OrdinalIgnoreCase))
        .Select(kv => kv[0].Trim())];

    // A workflow's lines that can run something: no comments, no step names, and a shell line continued with \, ` or ^ joined
    // to the lines it continues on.
    private static IEnumerable<string> Commands(string text)
    {
        var held = new StringBuilder();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r', ' ', '\t');
            if (Blank(line) || (held.Length == 0 && StepName().IsMatch(line)))
            {
                continue;
            }
            var trimmed = line.TrimStart();
            if (trimmed[^1] is '\\' or '`' or '^')
            {
                held.Append(trimmed[..^1]).Append(' ');
                continue;
            }
            yield return held.Append(trimmed).ToString();
            held.Clear();
        }
        if (held.Length > 0)
        {
            yield return held.ToString();
        }
    }

    private static string? Name(string[] lines) =>
        lines.Select(l => TopName().Match(l)).FirstOrDefault(m => m.Success) is { } match ? match.Groups[1].Value.Trim().Trim('\'', '"') : null;

    private static int Indent(string line) => line.Length - line.TrimStart().Length;

    private static bool Blank(string line) => line.Trim().Length == 0 || line.TrimStart().StartsWith('#');

    /// <summary>The line of the first <c>nuget push</c> that is no comment; null when there is none.</summary>
    private static int? PushStep(string[] lines)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            if (!Blank(lines[i]) && NugetPush().IsMatch(lines[i]))
            {
                return i;
            }
        }
        return null;
    }

    /// <summary>Whether the job that holds <paramref name="step"/> is gated by a tag, and by no branch: <c>if: startsWith(github.ref, 'refs/tags/v')</c>.</summary>
    private static bool TagOnly(string[] lines, int step)
    {
        var jobs = Array.FindIndex(lines, l => Jobs().IsMatch(l));
        if (jobs < 0 || jobs > step)
        {
            return false;
        }
        var jobIndent = lines.Skip(jobs + 1).Where(l => !Blank(l)).Select(Indent).DefaultIfEmpty(-1).First();
        var start = jobs;
        for (var i = step; i > jobs; i--)
        {
            if (!Blank(lines[i]) && Indent(lines[i]) == jobIndent)
            {
                start = i;
                break;
            }
        }
        var end = lines.Length;
        for (var i = step + 1; i < lines.Length; i++)
        {
            if (!Blank(lines[i]) && Indent(lines[i]) <= jobIndent)
            {
                end = i;
                break;
            }
        }
        var gates = lines[start..end].Where(l => !Blank(l) && IfLine().IsMatch(l)).ToArray();
        return gates.Any(g => g.Contains("refs/tags", StringComparison.Ordinal)) && !gates.Any(g => g.Contains("refs/heads", StringComparison.Ordinal));
    }

    /// <summary>Whether the workflow runs on a push to a branch: <c>on: push</c>, <c>on: [push]</c>, or a <c>push:</c> that is not tags only.</summary>
    private static bool PushesOnBranch(string[] lines)
    {
        var on = Array.FindIndex(lines, l => On().IsMatch(l));
        if (on < 0)
        {
            return false;
        }
        var inline = On().Match(lines[on]).Groups[1].Value.Trim();
        if (inline.Length > 0 && !inline.StartsWith('#'))
        {
            return PushWord().IsMatch(inline);
        }

        var childIndent = -1;
        for (var i = on + 1; i < lines.Length; i++)
        {
            if (Blank(lines[i]))
            {
                continue;
            }
            var indent = Indent(lines[i]);
            if (indent == 0)
            {
                break;
            }
            childIndent = childIndent < 0 ? indent : childIndent;
            if (indent != childIndent)
            {
                continue;
            }
            var trimmed = lines[i].Trim();
            if (Regex.IsMatch(trimmed, @"^-\s*push\b"))
            {
                return true;
            }
            if (!Regex.IsMatch(trimmed, @"^push\s*:"))
            {
                continue;
            }
            var rest = trimmed[(trimmed.IndexOf(':') + 1)..].Trim();
            if (rest.Length > 0 && !rest.StartsWith('#'))
            {
                return !(rest.Contains("tags", StringComparison.Ordinal) && !rest.Contains("branches", StringComparison.Ordinal));
            }
            var keys = new List<string>();
            for (var j = i + 1; j < lines.Length && (Blank(lines[j]) || Indent(lines[j]) > childIndent); j++)
            {
                if (!Blank(lines[j]) && Regex.Match(lines[j].Trim(), @"^(branches|branches-ignore|tags|tags-ignore|paths|paths-ignore)\s*:") is { Success: true } key)
                {
                    keys.Add(key.Groups[1].Value);
                }
            }
            return !(keys.Any(k => k.StartsWith("tags", StringComparison.Ordinal)) && !keys.Any(k => k.StartsWith("branches", StringComparison.Ordinal)));
        }
        return false;
    }

    [GeneratedRegex(@"^name\s*:\s*(\S.*)$")]
    private static partial Regex TopName();

    [GeneratedRegex(@"\bnuget\s+push\b")]
    private static partial Regex NugetPush();

    [GeneratedRegex(@"\bdotnet\s+pack\b|(?:^|\s)[-/]t(?:arget)?:\S*\bpack\b", RegexOptions.IgnoreCase)]
    private static partial Regex PackStep();

    [GeneratedRegex(@"[^\s""'=]+\.(?:cs|fs|vb)proj\b", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectFile();

    [GeneratedRegex(@"(?:^|\s)(?:--?|/)(?:p|property):(\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex SetSwitch();

    [GeneratedRegex(@"GeneratePackageOnBuild\s*=\s*true\b", RegexOptions.IgnoreCase)]
    private static partial Regex OnBuild();

    [GeneratedRegex(@"^\s*(?:-\s*)?name\s*:")]
    private static partial Regex StepName();

    [GeneratedRegex(@"^jobs\s*:")]
    private static partial Regex Jobs();

    [GeneratedRegex(@"^\s*(?:-\s*)?if\s*:")]
    private static partial Regex IfLine();

    [GeneratedRegex(@"^[""']?on[""']?\s*:(.*)$")]
    private static partial Regex On();

    [GeneratedRegex(@"\bpush\b")]
    private static partial Regex PushWord();
}

/// <summary>
/// What a publish workflow packs (<see cref="PublishShape.Packs"/>): whether it packs at all, whether every packable project, and
/// the project files it names, and, per pack step, the properties it sets to true (pilot #1958: a DebugTwin pack step makes the
/// project's second, conditioned package id).
/// </summary>
public sealed record PackSteps(bool Any, bool All, IReadOnlyList<string> Projects, IReadOnlyList<PackedStep>? Each = null)
{
    /// <summary>Whether a pack step names <paramref name="path"/> (by file name, as <see cref="Names"/>) and sets <paramref name="property"/> to true.</summary>
    public bool Sets(string path, string property) =>
        (Each ?? []).Any(step => step.Sets.Contains(property, StringComparer.OrdinalIgnoreCase)
            && step.Projects.Any(p => string.Equals(Path.GetFileName(p.Replace('\\', '/')), Path.GetFileName(path.Replace('\\', '/')), StringComparison.OrdinalIgnoreCase)));

    /// <summary>Whether <paramref name="path"/> (a project's path in the repo) is one the workflow names: by its file name, as a step
    /// run from another directory names it by a path of its own.</summary>
    public bool Names(string path) =>
        Projects.Any(p => string.Equals(Path.GetFileName(p.Replace('\\', '/')), Path.GetFileName(path.Replace('\\', '/')), StringComparison.OrdinalIgnoreCase));
}

/// <summary>One pack step of a publish workflow: the project files it names and the properties it sets to true.</summary>
public sealed record PackedStep(IReadOnlyList<string> Projects, IReadOnlyList<string> Sets);
