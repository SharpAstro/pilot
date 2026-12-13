using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Job object and cgroup code belongs in Node.Lib (SharpAstro/.github#19): pilot starts, ends and measures its jobs through
/// <c>DetachedProcess</c>, and reads its own job and cgroup through <c>OwnProcess</c>. A call to the job object API (making,
/// opening, assigning, ending, setting or querying a job, or asking whether a process is in one), to <c>systemd-run</c>, or a
/// read of <c>/proc/self/cgroup</c>, in a source file outside the two test projects means that code came back.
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
        "IsProcessInJob",
        "QueryInformationJobObject",
        "/proc/self/cgroup",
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
        Find(["fine", "if (!IsProcessInJob(h, 0, out var inJob))"]).ShouldBe("2: IsProcessInJob");
        Find(["QueryInformationJobObject(0, 9, buffer, 256, out _)"]).ShouldBe("1: QueryInformationJobObject");
        Find(["fine", "File.ReadAllText(\"/proc/self/cgroup\")"]).ShouldBe("2: /proc/self/cgroup");
        Find(["fine"]).ShouldBeNull();
    }
}
