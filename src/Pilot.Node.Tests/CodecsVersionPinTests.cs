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
            .ToDictionary(e => (string)e.Attribute("Include")!, e => (string?)e.Attribute("Version"), StringComparer.OrdinalIgnoreCase);
        var ids = Directory.EnumerateFiles(src, "*.csproj", SearchOption.AllDirectories)
            .SelectMany(f => XDocument.Load(f).Descendants("SiblingReference"))
            .Where(e => (string?)e.Attribute("Repo") == "Codecs")
            .Select(e => (string)e.Attribute("Include")!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        ids.ShouldNotBeEmpty();
        foreach (var id in ids)
        {
            pins.TryGetValue(id, out var version).ShouldBeTrue($"{id} has no PackageVersion");
            version.ShouldBe($"$({Variable})", $"{id} must be pinned to the Codecs variable");
        }
    }
}
