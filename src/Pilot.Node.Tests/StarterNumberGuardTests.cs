using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2299: a process that may outlive its starter keeps the starter's number taken, so every start outside the tests has
/// <c>StarterNumber.KeepIn</c> right after it, or is listed here as one that needs none. Read from the sources, so a new start of
/// <c>pilot-node</c>, <c>pilot-gui</c> or <c>pilot-buddy</c> fails this until it says which it is. <c>ContainedProcess.Start</c> is not
/// looked for: its children end with the node.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed partial class StarterNumberGuardTests
{
    /// <summary>How many lines after a start the hold may be.</summary>
    private const int Beside = 12;

    // Every start with no hold, by file: how many there are, and why that is right.
    private static readonly Dictionary<string, (int Starts, string Why)> Needless = new(StringComparer.Ordinal)
    {
        ["Pilot.Commands/McpServer.cs"] = (1, "a child the server talks to and waits for"),
        ["Pilot.Node/Autostart.cs"] = (1, "systemctl, waited for"),
        ["Pilot.Node/Flights/BuildCache.cs"] = (1, "a tool, waited for"),
        ["Pilot.Node/Flights/CloudProcess.cs"] = (1, "a cloud tool the node waits for"),
        ["Pilot.Node/Flights/DetachedShell.cs"] = (1, "the Unix job start: only Windows picks a tree by parent number alone"),
        ["Pilot.Node/Flights/MachineGpuCounters.cs"] = (1, "nvidia-smi, waited for"),
        ["Pilot.Node/Flights/ScriptBlobXz.cs"] = (1, "xz, waited for"),
        ["Pilot.Node/Flights/ScriptReview.cs"] = (1, "a tool, waited for"),
        ["Pilot.Node/MachineRestarts.cs"] = (1, "wevtutil, waited for"),
        ["Pilot.Node/MergeGuard.cs"] = (1, "git or gh, waited for"),
        ["Pilot.Node/NodeSetup.cs"] = (4, "setup's tools, its elevated step and the terminals it opens for a person: none is a node, a job or the window"),
        ["Pilot.Node/SshTunnels.cs"] = (1, "ssh, ended with the node"),
        ["Pilot.Node/Updates/FileHolders.cs"] = (1, "a tool, waited for"),
        ["Pilot.Node/Updates/NodeUpdater.cs"] = (1, "pilot-node --version, waited for"),
        ["Pilot.Ui/EditorOpen.cs"] = (1, "a person's editor"),
        ["Pilot.Ui/SystemOpen.cs"] = (1, "whatever the machine opens a file or a link with"),
    };

    // Process.Start (not ContainedProcess.Start), Node.Lib's detached start, the CreateProcess of the breakaway start, and a Process made to be started by hand.
    [GeneratedRegex(@"\bProcess\.Start\(|\bDetachedProcess\.Start\(|\bWin32ProcessStart\.TryStart\(|\bnew (?:System\.Diagnostics\.)?Process\b\s*[({]")]
    private static partial Regex Starts();

    [GeneratedRegex(@"\bStarterNumber\.KeepIn\(")]
    private static partial Regex Keeps();

    /// <summary>The 1-based lines of the starts in <paramref name="lines"/> that have no hold beside them.</summary>
    private static IReadOnlyList<int> Unkept(IReadOnlyList<string> lines)
    {
        var found = new List<int>();
        for (var at = 0; at < lines.Count; at++)
        {
            if (IsCode(lines[at]) && Starts().IsMatch(lines[at])
                && !lines.Skip(at).Take(Beside + 1).Any(line => IsCode(line) && Keeps().IsMatch(line)))
            {
                found.Add(at + 1);
            }
        }
        return found;
    }

    private static bool IsCode(string line) => !line.TrimStart().StartsWith("//", StringComparison.Ordinal);

    [Fact]
    public void EveryStartOutsideTheTestsKeepsItsStartersNumberOrSaysWhyNot()
    {
        var src = Src();
        var wrong = new List<string>();
        var files = Directory.EnumerateDirectories(src)
            .Where(project => !project.EndsWith(".Tests", StringComparison.Ordinal) && Path.GetFileName(project) != "TestShared")
            .SelectMany(project => Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var name = Path.GetRelativePath(src, file).Replace('\\', '/');
            if (name.Contains("/bin/", StringComparison.Ordinal) || name.Contains("/obj/", StringComparison.Ordinal))
            {
                continue;
            }
            seen.Add(name);
            var unkept = Unkept(File.ReadAllLines(file));
            var allowed = Needless.TryGetValue(name, out var entry) ? entry.Starts : 0;
            if (unkept.Count != allowed)
            {
                wrong.Add($"{name}: {unkept.Count} starts without StarterNumber.KeepIn (lines {string.Join(", ", unkept)}), {allowed} listed");
            }
        }
        wrong.AddRange(Needless.Keys.Where(name => !seen.Contains(name)).Select(name => $"{name}: listed, but not there"));

        wrong.ShouldBeEmpty("call StarterNumber.KeepIn right after a start that may outlive this process, or list it in Needless with why");
    }

    [Fact]
    public void AStartWithNoHoldBesideItIsFound()
    {
        Unkept(["using var node = DetachedProcess.Start(binary, args);"]).ShouldBe([1]);
        Unkept(["var p = System.Diagnostics.Process.Start(start);", "// StarterNumber.KeepIn(p);"]).ShouldBe([1]);
        Unkept(["using var process = new Process { StartInfo = start };"]).ShouldBe([1]);
        Unkept(["using var process = Process.Start(start);", "StarterNumber.KeepIn(process);"]).ShouldBeEmpty();
        Unkept(["using var contained = ContainedProcess.Start(start, limits);"]).ShouldBeEmpty();
    }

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
}
