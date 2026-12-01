using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1544: a landing's consumers waited for every project packable by default, eight of which tianwen's CI never packs (only the
/// two that set GeneratePackageOnBuild are), so DIR345 waited for ids nuget.org has never had, and the ring was judged quiet as
/// slow indexing. Released is what the publish packs, and a wait for an id the feed has never had is said to be stuck.
/// </summary>
public sealed class PackageReleasedTests : PackageWaitTestsBase
{
    // A second project of the producer, Drawboard.Lib, that sets GeneratePackageOnBuild, and a consumer that names both packages.
    private void ReleaserWithAProjectThatPacksOnBuild(string libProject = "<PropertyGroup><PackageId>Drawboard.Lib</PackageId><GeneratePackageOnBuild>true</GeneratePackageOnBuild></PropertyGroup>")
    {
        MakeRepoAReleaser();
        Directory.CreateDirectory(Path.Combine(Repo, "src", "Lib"));
        File.WriteAllText(Path.Combine(Repo, "src", "Lib", "Lib.csproj"), $"<Project Sdk=\"Microsoft.NET.Sdk\">{libProject}</Project>\n");
        Commit(Repo, "a project that packs on build");
        File.WriteAllText(Path.Combine(Consumer, "src", "App", "App.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Drawboard.Core\" Version=\"1.*\" /><PackageReference Include=\"Drawboard.Lib\" Version=\"1.*\" /></ItemGroup></Project>\n");
        Commit(Consumer, "names both");
        _feed.Publish("Drawboard.Core", "1.2.5");
        _feed.Publish("Drawboard.Lib", "1.2.5");
    }

    [Fact]
    public async Task ARepoWhoseProjectsPackOnBuildReleasesOnlyThoseAndNotAProjectNothingPacks()
    {
        ReleaserWithAProjectThatPacksOnBuild();
        var node = NewRig();
        await TwoConnectedFlights(node);

        await LandProducer(node);

        // Drawboard.Core is packable by default, but the build packs only Drawboard.Lib and the workflow has no pack step.
        Flight(node, "SDL2").PackageWaits.Select(w => w.Id).ShouldBe(["Drawboard.Lib"]);
    }

    [Fact]
    public async Task AWorkflowThatPacksANamedProjectReleasesThatOneToo()
    {
        ReleaserWithAProjectThatPacksOnBuild();
        WriteWorkflow(Repo, PublishWorkflow.Replace("    - run: dotnet nuget push", "    - run: dotnet pack src/Core/Core.csproj -c Release\n    - run: dotnet nuget push"));
        Commit(Repo, "packs Core by name");
        var node = NewRig();
        await TwoConnectedFlights(node);

        await LandProducer(node);

        Flight(node, "SDL2").PackageWaits.Select(w => w.Id).Order().ShouldBe(["Drawboard.Core", "Drawboard.Lib"]);
    }

    [Fact]
    public async Task ARepoThatShowsNoWayItPacksIsTakenAsBeforeEveryPackableProject()
    {
        // As a repo that packs from a script: no pack step, no GeneratePackageOnBuild anywhere.
        ReleaserWithAProjectThatPacksOnBuild("<PropertyGroup><PackageId>Drawboard.Lib</PackageId></PropertyGroup>");
        var node = NewRig();
        await TwoConnectedFlights(node);

        await LandProducer(node);

        Flight(node, "SDL2").PackageWaits.Select(w => w.Id).Order().ShouldBe(["Drawboard.Core", "Drawboard.Lib"]);
    }

    [Fact]
    public async Task AWaitForAnIdNuGetHasNeverHadAfterItsPublishSucceededIsRaisedAsStuckNotSlow()
    {
        MakeRepoAReleaser();
        var node = NewRig();
        await TwoConnectedFlights(node);
        await LandProducer(node);
        _github.Runs[MergeCommit] = [RunOf("success", Start.AddMinutes(4))];

        _time.Advance(TimeSpan.FromMinutes(35));
        await node.Watch.LookAsync(Ct);

        var card = node.State.Cards().Where(c => c.Kind == PackageWatch.LateKind).ShouldHaveSingleItem();
        card.Title.ShouldBe("SDL2 waits for Drawboard.Core 1.2, which nuget.org has never had: its publish does not push it");
        card.Detail.ShouldNotBeNull().ShouldContain("nuget.org has never had Drawboard.Core at any version");
        card.Detail.ShouldContain("this wait will not end by itself");
    }

    [Fact]
    public void WhatAPublishWorkflowPacksIsReadFromItsSteps()
    {
        var none = PublishShape.Packs(PublishWorkflow);
        (none.Any, none.All, none.Projects.Count).ShouldBe((false, false, 0));

        var named = PublishShape.Packs("steps:\n- run: dotnet pack src/DIR.Lib/DIR.Lib.csproj -c Debug -p:GeneratePackageOnBuild=false -o x\n- run: dotnet nuget push **/*.nupkg");
        (named.Any, named.All).ShouldBe((true, false));
        named.Projects.ShouldBe(["src/DIR.Lib/DIR.Lib.csproj"]);
        named.Names("src/DIR.Lib/DIR.Lib.csproj").ShouldBeTrue();
        named.Names("src/Other/Other.csproj").ShouldBeFalse();

        // A pack of the solution, an MSBuild Pack target, and a build that packs every project: all of them.
        PublishShape.Packs("- run: dotnet pack -c Release").All.ShouldBeTrue();
        PublishShape.Packs("- run: dotnet pack src/Lib.slnx -c Release").All.ShouldBeTrue();
        PublishShape.Packs("- run: msbuild -t:Restore;Pack").All.ShouldBeTrue();
        PublishShape.Packs("- run: dotnet build -c Release -p:GeneratePackageOnBuild=true").All.ShouldBeTrue();

        // A project named on the line a shell continues to.
        PublishShape.Packs("- run: |\n    dotnet pack \\\n      LALR.CC/LALR.CC.csproj -c Release").Projects.ShouldBe(["LALR.CC/LALR.CC.csproj"]);

        // A comment and a step's name pack nothing.
        PublishShape.Packs("# dotnet pack is not run here\n- name: dotnet pack\n  run: dotnet build").Any.ShouldBeFalse();
    }

    [Fact]
    public void AProjectsOwnGeneratePackageOnBuildIsRead()
    {
        PackageReleases.GeneratesOnBuild("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><GeneratePackageOnBuild>true</GeneratePackageOnBuild></PropertyGroup></Project>").ShouldBe(true);
        PackageReleases.GeneratesOnBuild("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><GeneratePackageOnBuild>false</GeneratePackageOnBuild></PropertyGroup></Project>").ShouldBe(false);
        PackageReleases.GeneratesOnBuild("<Project Sdk=\"Microsoft.NET.Sdk\" />").ShouldBeNull();
    }
}
