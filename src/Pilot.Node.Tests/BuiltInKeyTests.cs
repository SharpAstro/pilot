using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The key for signing in with GitHub that pilot's downloads carry (#774): a variable at the build, which the project file writes into the node and <see cref="GitHubSignIn.KeyIn"/> reads there. One of the three
/// without the others gives a pilot that asks its person for a key, which nobody would see before it is out. File reads and reflection only.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed class BuiltInKeyTests
{
    private const string Variable = "PILOT_SIGN_IN_KEY";

    private static string Repo()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Pilot.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new InvalidOperationException("no folder holding src/Pilot.slnx above the test's directory");
    }

    private static XElement InProject() => XDocument.Load(Path.Combine(Repo(), "src", "Pilot.Node", "Pilot.Node.csproj")).Descendants("AssemblyMetadata").ShouldHaveSingleItem();

    [Fact]
    public void TheNodeIsBuiltWithTheVariableWhereThereIsOne()
    {
        var item = InProject();

        ((string?)item.Attribute("Value")).ShouldBe($"$({Variable})");
        ((string?)item.Parent.ShouldNotBeNull().Attribute("Condition")).ShouldBe($"'$({Variable})' != ''");
    }

    [Theory]
    [InlineData("AIza-built-in", "AIza-built-in")]
    [InlineData(" AIza-built-in\n", "AIza-built-in")]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void WhatTheProjectWroteIsWhatTheNodeReads(string? written, string? read)
    {
        var about = typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)]).ShouldNotBeNull();
        CustomAttributeBuilder[] carried = [new(about, ["Another", "thing"]), .. written is null ? [] : new CustomAttributeBuilder[] { new(about, [(string?)InProject().Attribute("Include"), written]) }];

        GitHubSignIn.KeyIn(AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("a-build-of-pilot"), AssemblyBuilderAccess.Run, carried)).ShouldBe(read);
    }

    [Theory]
    [InlineData("dotnet.yml")]
    [InlineData("release.yml")]
    public void EveryPublishOfTheNodeHasTheVariable(string workflow)
    {
        var steps = Regex.Split(File.ReadAllText(Path.Combine(Repo(), ".github", "workflows", workflow)), @"^\s*- (?=name:|uses:|run:)", RegexOptions.Multiline);
        var publishes = steps.Where(step => step.Contains("dotnet publish", StringComparison.Ordinal) && step.Contains("Pilot.Node", StringComparison.Ordinal)).ToList();

        publishes.ShouldNotBeEmpty();
        publishes.ShouldAllBe(step => Regex.IsMatch(step, $@"^ +{Variable}: \${{{{ secrets\.{Variable} }}}}\s*$", RegexOptions.Multiline));
    }
}
