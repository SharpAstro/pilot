using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A part of an assembly version ends at 65534, and the SDK makes <c>AssemblyVersion</c> from CI's <c>-p:Version</c> (<c>2.2.&lt;run&gt;&lt;attempt&gt;</c>)
/// where none is set: run 6554 attempt 1 gives 65541, CS7034 (pilot #2181). The assembly version is MAJOR.MINOR.0.0, and the file version of
/// what a workflow publishes is passed by name, since the SDK would otherwise take it from the assembly version. File reads and reflection only.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed class AssemblyVersionTests
{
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

    private static XDocument Props() => XDocument.Load(Path.Combine(Src(), "Directory.Build.props"));

    [Fact]
    public void TheAssemblyVersionIsMajorMinorZeroZeroAndSetOnce()
    {
        var set = Props().Descendants("AssemblyVersion").ToList();
        set.Count.ShouldBe(1, "src/Directory.Build.props sets AssemblyVersion exactly once");
        set[0].Value.Trim().ShouldBe("$(VersionMajorMinor).0.0");
        set[0].AncestorsAndSelf().ShouldAllBe(e => e.Attribute("Condition") == null);
    }

    // Proves something only in a build given -p:Version, as CI's: a plain local build is MAJOR.MINOR.0 anyway.
    [Fact]
    public void TheBuiltAssembliesCarryMajorMinorZeroZero()
    {
        var majorMinor = Props().Descendants("VersionMajorMinor").Single().Value.Trim();
        var expected = Version.Parse($"{majorMinor}.0.0");
        Assembly[] built =
        [
            typeof(Pilot.Contracts.AdmissionRow).Assembly,
            typeof(Pilot.Node.Autopilot).Assembly,
            typeof(Pilot.Commands.CardLinks).Assembly,
            typeof(Pilot.Cli.NamedByPilot).Assembly,
            typeof(AssemblyVersionTests).Assembly,
        ];
        foreach (var assembly in built)
        {
            var name = assembly.GetName();
            name.Version.ShouldBe(expected, name.Name);
        }
    }

    private static readonly Regex DotnetCommand = new(@"\bdotnet\s+(restore|build|test|publish|pack|msbuild|run)\b", RegexOptions.Compiled);

    /// <summary>A workflow's commands with <c>\</c> continuations joined, comments left out.</summary>
    private static IEnumerable<string> Commands(string file)
    {
        var lines = File.ReadAllLines(file);
        for (var i = 0; i < lines.Length; i++)
        {
            var text = lines[i].Trim();
            if (text.StartsWith('#'))
            {
                continue;
            }
            while (text.EndsWith('\\') && i + 1 < lines.Length)
            {
                text = text[..^1].TrimEnd() + " " + lines[++i].Trim();
            }
            yield return text;
        }
    }

    [Fact]
    public void EveryWorkflowCommandPassingTheVersionPassesTheFileVersion()
    {
        var workflows = Path.Combine(Path.GetDirectoryName(Src()).ShouldNotBeNull(), ".github", "workflows");
        var versioned = Directory.EnumerateFiles(workflows, "*.yml")
            .SelectMany(f => Commands(f).Select(c => (File: Path.GetFileName(f), Command: c)))
            .Where(c => DotnetCommand.IsMatch(c.Command) && c.Command.Contains("-p:Version=", StringComparison.Ordinal))
            .ToList();

        // dotnet.yml's build and beta publish, release.yml's publish: found, so the test cannot pass on nothing.
        versioned.ShouldContain(c => c.File == "dotnet.yml" && c.Command.Contains("dotnet build", StringComparison.Ordinal));
        versioned.ShouldContain(c => c.File == "dotnet.yml" && c.Command.Contains("dotnet publish", StringComparison.Ordinal));
        versioned.ShouldContain(c => c.File == "release.yml" && c.Command.Contains("dotnet publish", StringComparison.Ordinal));

        var bad = versioned.Where(c => !c.Command.Contains("-p:FileVersion=", StringComparison.Ordinal))
            .Select(c => $"{c.File}: {c.Command}")
            .ToList();
        bad.ShouldBeEmpty("a command given -p:Version= is given -p:FileVersion= too (pilot #2181):\n" + string.Join('\n', bad));
    }
}
