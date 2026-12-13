using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Job object and cgroup code belongs in Node.Lib (SharpAstro/.github#19): pilot starts, ends and measures its jobs through
/// <c>DetachedProcess</c>. A call to the job object API, or to <c>systemd-run</c>, in a source file outside the two test projects
/// means that code came back.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed class JobObjectCodeGuardTests
{
    private static readonly string[] Banned =
    [
        "CreateJobObject",
        "OpenJobObject",
        "AssignProcessToJobObject",
        "TerminateJobObject",
        "SetInformationJobObject",
        "systemd-run",
    ];

    private static readonly string[] Skipped = ["Pilot.Node.Tests", "Pilot.Gui.Tests", "bin", "obj", "artifacts"];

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

    /// <summary>The first place in <paramref name="lines"/> that names banned code, as "line: name", or null.</summary>
    internal static string? Find(IEnumerable<string> lines)
    {
        var number = 0;
        foreach (var line in lines)
        {
            number++;
            if (Banned.FirstOrDefault(b => line.Contains(b, StringComparison.Ordinal)) is { } hit)
            {
                return $"{number}: {hit}";
            }
        }
        return null;
    }

    [Fact]
    public void NoSourceOutsideTheTestsMakesJobObjectsOrSystemdScopes()
    {
        var src = Src();
        var found = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(src, f).Split(Path.DirectorySeparatorChar).Any(Skipped.Contains))
            .Select(f => (File: Path.GetRelativePath(src, f), Hit: Find(File.ReadLines(f))))
            .Where(x => x.Hit is not null)
            .Select(x => $"src/{x.File.Replace('\\', '/')}:{x.Hit}")
            .ToList();

        found.ShouldBeEmpty("job object and cgroup code belongs in Node.Lib (SharpAstro/.github#19): start a job through DetachedProcess instead");
    }

    [Fact]
    public void TheGuardNamesTheLineOfAHit()
    {
        Find(["fine", "var j = CreateJobObjectW(0, name);"]).ShouldBe("2: CreateJobObject");
        Find(["fine"]).ShouldBeNull();
    }
}
