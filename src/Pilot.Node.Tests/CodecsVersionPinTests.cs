using System.Text.RegularExpressions;
using System.Xml.Linq;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The Codecs repo's packages ride one variable, <c>SharpAstroCodecsVersion</c>, so CI can pass the exact version build/codecs_version.py
/// chose (pilot #1813). A package of that repo pinned by hand would restore on its own version and meet the others in one graph.
/// File reads only.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed class CodecsVersionPinTests
{
    private const string Variable = "SharpAstroCodecsVersion";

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

    [Fact]
    public void TheVariableIsAMajorMinorWildcard()
    {
        var doc = XDocument.Load(Path.Combine(Src(), "Directory.Packages.props"));
        var values = doc.Descendants(Variable).Select(e => e.Value.Trim()).ToList();
        values.Count.ShouldBe(1);
        Regex.IsMatch(values[0], @"^\d+\.\d+\.\*$").ShouldBeTrue(values[0]);
    }

    [Fact]
    public void EveryCodecsPackageIsPinnedToTheVariable()
    {
        var src = Src();
        var pins = XDocument.Load(Path.Combine(src, "Directory.Packages.props")).Descendants("PackageVersion")
            .ToDictionary(e => (string)e.Attribute("Include").ShouldNotBeNull(), e => (string?)e.Attribute("Version"), StringComparer.OrdinalIgnoreCase);
        var ids = Directory.EnumerateFiles(src, "*.csproj", SearchOption.AllDirectories)
            .SelectMany(f => XDocument.Load(f).Descendants("SiblingReference"))
            .Where(e => (string?)e.Attribute("Repo") == "Codecs")
            .Select(e => (string)e.Attribute("Include").ShouldNotBeNull())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        ids.ShouldNotBeEmpty();
        foreach (var id in ids)
        {
            pins.TryGetValue(id, out var version).ShouldBeTrue($"{id} has no PackageVersion");
            version.ShouldBe($"$({Variable})", $"{id} must be pinned to the Codecs variable");
        }
    }

    private static string RepoRoot() => Path.GetDirectoryName(Src()).ShouldNotBeNull();

    private static readonly Regex DotnetCommand = new(@"\bdotnet\s+(restore|build|test|publish)\b", RegexOptions.Compiled);

    /// <summary>A workflow's lines with <c>\</c> continuations joined: (1-based line the command starts on, text).</summary>
    private static List<(int Line, string Text)> Logical(string[] lines)
    {
        var result = new List<(int, string)>();
        for (var i = 0; i < lines.Length; i++)
        {
            var start = i + 1;
            var text = lines[i].TrimEnd();
            while (text.EndsWith('\\') && i + 1 < lines.Length)
            {
                text = text[..^1].TrimEnd() + " " + lines[++i].Trim();
            }
            result.Add((start, text));
        }
        return result;
    }

    /// <summary>Each job's name with its logical lines: a job is a two-space-indented key under <c>jobs:</c>.</summary>
    private static List<(string Job, List<(int Line, string Text)> Lines)> Jobs(string file)
    {
        var all = Logical(File.ReadAllLines(Path.Combine(RepoRoot(), ".github", "workflows", file)));
        var jobs = new List<(string, List<(int, string)>)>();
        var inJobs = false;
        foreach (var l in all)
        {
            if (Regex.IsMatch(l.Text, @"^\S"))
            {
                inJobs = l.Text.StartsWith("jobs:", StringComparison.Ordinal);
                continue;
            }
            if (!inJobs)
            {
                continue;
            }
            var m = Regex.Match(l.Text, @"^  ([A-Za-z0-9_-]+):\s*$");
            if (m.Success)
            {
                jobs.Add((m.Groups[1].Value, []));
            }
            else if (jobs.Count > 0)
            {
                jobs[^1].Item2.Add(l);
            }
        }
        return jobs;
    }

    private static bool IsComment(string text) => text.TrimStart().StartsWith('#');

    [Theory]
    [InlineData("dotnet.yml")]
    [InlineData("release.yml")]
    public void EveryDotnetCommandCarriesTheCodecsVersion(string file)
    {
        var bad = new List<string>();
        foreach (var (job, lines) in Jobs(file))
        {
            foreach (var (line, text) in lines.Where(l => !IsComment(l.Text) && DotnetCommand.IsMatch(l.Text)))
            {
                if (!text.Contains($"-p:{Variable}=", StringComparison.Ordinal))
                {
                    bad.Add($"{file}, job {job}, line {line}: {text.Trim()}");
                }
            }
        }
        bad.ShouldBeEmpty($"every dotnet restore, build, test and publish takes -p:{Variable}= (pilot #1813):\n" + string.Join('\n', bad));
    }

    [Theory]
    [InlineData("dotnet.yml")]
    [InlineData("release.yml")]
    public void EveryJobRunningDotnetChecksTheRestore(string file)
    {
        var bad = new List<string>();
        foreach (var (job, lines) in Jobs(file))
        {
            var dotnet = lines.Where(l => !IsComment(l.Text) && DotnetCommand.IsMatch(l.Text)).ToList();
            if (dotnet.Count == 0)
            {
                continue;
            }
            // The commands that restore: restore and publish, else the first build or test (which restores implicitly).
            var restoring = dotnet.Where(l => Regex.IsMatch(l.Text, @"\bdotnet\s+(restore|publish)\b")).ToList();
            var lastDotnet = restoring.Count > 0 ? restoring[^1] : dotnet[0];
            var check = lines.Where(l => !IsComment(l.Text) && l.Text.Contains("codecs_version.py check-assets", StringComparison.Ordinal)).ToList();
            if (check.Count == 0)
            {
                bad.Add($"{file}, job {job}, line {lastDotnet.Line}: runs dotnet but never codecs_version.py check-assets");
            }
            else if (check[^1].Line < lastDotnet.Line)
            {
                bad.Add($"{file}, job {job}, line {check[^1].Line}: check-assets runs before the job's last restoring dotnet command (line {lastDotnet.Line})");
            }
        }
        bad.ShouldBeEmpty(string.Join('\n', bad));
    }

    [Fact]
    public void TheChangesJobResolvesAndTestsTheResolver()
    {
        var changes = Jobs("dotnet.yml").Single(j => j.Job == "changes").Lines.Where(l => !IsComment(l.Text)).Select(l => l.Text).ToList();
        changes.ShouldContain(t => t.Contains("codecs_version.py resolve", StringComparison.Ordinal), "dotnet.yml, job changes: no codecs_version.py resolve");
        changes.ShouldContain(t => t.Contains("unittest discover -s build", StringComparison.Ordinal), "dotnet.yml, job changes: no unittest discover -s build");
    }

    [Fact]
    public void TheChangesJobsFetchDepthCannotBeZeroByExpression()
    {
        // `cond && 0 || 1` is 1: 0 is falsy in an Actions expression, so a PR got a shallow clone and its diff failed (pilot #1813).
        var bad = File.ReadAllLines(Path.Combine(RepoRoot(), ".github", "workflows", "dotnet.yml"))
            .Select((t, i) => (Line: i + 1, Text: t))
            .Where(l => l.Text.Contains("fetch-depth:", StringComparison.Ordinal) && Regex.IsMatch(l.Text, @"&&\s*0\s*\|\|"))
            .Select(l => $"dotnet.yml, line {l.Line}: {l.Text.Trim()}")
            .ToList();
        bad.ShouldBeEmpty("fetch-depth must use strings ('0' && ... || '1'):\n" + string.Join('\n', bad));
    }

    [Fact]
    public void BuildIsInBothPathFilters()
    {
        var lines = File.ReadAllLines(Path.Combine(RepoRoot(), ".github", "workflows", "dotnet.yml"));
        lines.ShouldContain(l => l.TrimStart().StartsWith("paths:", StringComparison.Ordinal) && l.Contains("'build/**'", StringComparison.Ordinal),
            "dotnet.yml: the push paths lack 'build/**'");
        lines.ShouldContain(l => l.Contains("grep -qE", StringComparison.Ordinal) && l.Contains("build/", StringComparison.Ordinal),
            "dotnet.yml: the changes job's diff regex lacks build/");
    }
}
