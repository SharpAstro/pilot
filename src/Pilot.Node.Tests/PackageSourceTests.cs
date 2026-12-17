using System.Xml.Linq;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot restores from nuget.org alone (pilot #1951): a second inherited feed is NU1507 under central package management
/// and fails a Release restore. File reads only.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed class PackageSourceTests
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

    [Fact]
    public void NugetConfigClearsTheInheritedSourcesAndNamesOnlyNugetOrg()
    {
        var sources = XDocument.Load(Path.Combine(Src(), "nuget.config")).Root.ShouldNotBeNull()
            .Element("packageSources").ShouldNotBeNull("src/nuget.config needs a <packageSources> element")
            .Elements().ToList();
        sources.Count.ShouldBe(2, "src/nuget.config packageSources must be <clear /> then the one nuget.org source (pilot #1951)");
        sources[0].Name.LocalName.ShouldBe("clear", "the first entry must be <clear />, or a user-level feed is inherited and restore fails NU1507");
        sources[1].Name.LocalName.ShouldBe("add");
        ((string?)sources[1].Attribute("key")).ShouldBe("nuget.org", "the key must stay nuget.org (sibling configs merge by key)");
        ((string?)sources[1].Attribute("value")).ShouldBe("https://api.nuget.org/v3/index.json");
    }

    [Fact]
    public void NoBuildFileSilencesNU1507()
    {
        var bad = Directory.EnumerateFiles(Src(), "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(f => File.ReadAllText(f).Contains("NU1507", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(Src(), f))
            .ToList();
        bad.ShouldBeEmpty("do not silence NU1507; fix the package sources in src/nuget.config instead:\n" + string.Join('\n', bad));
    }
}
