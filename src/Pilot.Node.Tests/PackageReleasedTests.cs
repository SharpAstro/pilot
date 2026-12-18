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

    // #1958: DIR.Lib writes <PackageID> (capital D), with a DebugTwin-conditioned second id.
    private const string DirLibMain = "<PropertyGroup><PackageID>SharpAstro.DIR</PackageID><GeneratePackageOnBuild>true</GeneratePackageOnBuild></PropertyGroup>";
    private const string DirLibTwin = "<PropertyGroup Condition=\"'$(DebugTwin)' == 'true'\"><PackageID>SharpAstro.DIR.Debug</PackageID></PropertyGroup>";

    private void DirLibRepo(string projectBody, params string[] consumed)
    {
        MakeRepoAReleaser();
        Directory.CreateDirectory(Path.Combine(Repo, "src", "DIR.Lib"));
        File.WriteAllText(Path.Combine(Repo, "src", "DIR.Lib", "DIR.Lib.csproj"), $"<Project Sdk=\"Microsoft.NET.Sdk\">{projectBody}</Project>\n");
        Commit(Repo, "DIR.Lib writes PackageID");
        File.WriteAllText(Path.Combine(Consumer, "src", "App", "App.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>" + string.Concat(consumed.Select(id => $"<PackageReference Include=\"{id}\" Version=\"1.*\" />")) + "</ItemGroup></Project>\n");
        Commit(Consumer, "names the package");
        foreach (var id in consumed)
        {
            _feed.Publish(id, "1.2.5");
        }
    }

    private async Task<string[]> WaitsAfterLanding()
    {
        var node = NewRig();
        await TwoConnectedFlights(node);
        await LandProducer(node);
        return [.. Flight(node, "SDL2").PackageWaits.Select(w => w.Id).Order()];
    }

    [Fact]
    public async Task AProjectThatWritesPackageIDInCapitalsIsWaitedForUnderThatIdNeverItsFileName()
    {
        DirLibRepo(DirLibMain, "SharpAstro.DIR");

        // On main's code: IdOf finds no PackageId (case-sensitive LocalName) and returns the file name, so the wait is DIR.Lib.
        (await WaitsAfterLanding()).ShouldBe(["SharpAstro.DIR"]);
    }

    [Fact]
    public async Task ADebugTwinsConditionedIdIsNeverTakenAsTheMainIdAndIsNotWaitedForWhenNothingPacksIt()
    {
        DirLibRepo(DirLibMain + DirLibTwin, "SharpAstro.DIR", "SharpAstro.DIR.Debug");

        // On main's code a case-blind LastOrDefault alone would pick SharpAstro.DIR.Debug; the publish packs no twin.
        (await WaitsAfterLanding()).ShouldBe(["SharpAstro.DIR"]);
    }

    [Fact]
    public async Task ADebugTwinIsWaitedForAsItsOwnPackageWhenThePublishPacksItAndTheConsumerNamesIt()
    {
        DirLibRepo(DirLibMain + DirLibTwin, "SharpAstro.DIR", "SharpAstro.DIR.Debug");
        WriteWorkflow(Repo, PublishWorkflow.Replace("    - run: dotnet nuget push",
            "    - run: dotnet pack src/DIR.Lib/DIR.Lib.csproj -c Debug -p:DebugTwin=true -p:GeneratePackageOnBuild=false -o artifacts/debug-twin\n    - run: dotnet nuget push"));
        Commit(Repo, "packs the twin");

        (await WaitsAfterLanding()).ShouldBe(["SharpAstro.DIR", "SharpAstro.DIR.Debug"]);
    }

    [Fact]
    public async Task ADebugTwinThePublishPacksIsNotWaitedForByAConsumerThatNamesOnlyTheMainId()
    {
        DirLibRepo(DirLibMain + DirLibTwin, "SharpAstro.DIR");
        WriteWorkflow(Repo, PublishWorkflow.Replace("    - run: dotnet nuget push",
            "    - run: dotnet pack src/DIR.Lib/DIR.Lib.csproj -c Debug /p:DebugTwin=true -o artifacts/debug-twin\n    - run: dotnet nuget push"));
        Commit(Repo, "packs the twin");

        (await WaitsAfterLanding()).ShouldBe(["SharpAstro.DIR"]);
    }

    [Fact]
    public void PropertyAndItemNamesAreReadInAnyCaseAndTheUnconditionedValueWins()
    {
        string Project(string body) => $"<Project Sdk=\"Microsoft.NET.Sdk\">{body}</Project>";
        PackageReleases.IdOf(Project("<PropertyGroup><packageid>Org.Lib</packageid></PropertyGroup>"), "Lib", true).ShouldBe("Org.Lib");
        PackageReleases.IdOf(Project("<PropertyGroup><ISPACKABLE>false</ISPACKABLE></PropertyGroup>"), "Lib", true).ShouldBeNull();
        PackageReleases.IdOf(Project("<ItemGroup><packagereference include=\"microsoft.net.test.sdk\" /></ItemGroup>"), "Lib.Tests", true).ShouldBeNull();
        PackageReleases.IdOf(Project("<PropertyGroup><OUTPUTTYPE>exe</OUTPUTTYPE></PropertyGroup>"), "App", true).ShouldBeNull();
        PackageReleases.GeneratesOnBuild(Project("<PropertyGroup><GENERATEPACKAGEONBUILD>true</GENERATEPACKAGEONBUILD></PropertyGroup>")).ShouldBe(true);

        // Only a conditioned id: it counts, as before.
        PackageReleases.IdOf(Project("<PropertyGroup Condition=\"'$(Configuration)' == 'Release'\"><PackageId>Org.Release</PackageId></PropertyGroup>"), "Lib", true).ShouldBe("Org.Release");
        // An unconditioned id written before a conditioned one still wins; a condition on the element or the group counts alike.
        PackageReleases.IdOf(Project("<PropertyGroup><PackageId>Org.Lib</PackageId></PropertyGroup><PropertyGroup condition=\"'$(DebugTwin)' == 'true'\"><PackageId>Org.Lib.Debug</PackageId></PropertyGroup>"), "Lib", true).ShouldBe("Org.Lib");
        PackageReleases.IdOf(Project("<PropertyGroup><PackageId>Org.Lib</PackageId><PackageId CONDITION=\"'$(X)' == 'true'\">Org.Lib.X</PackageId></PropertyGroup>"), "Lib", true).ShouldBe("Org.Lib");
        // The last unconditioned of several.
        PackageReleases.IdOf(Project("<PropertyGroup><PackageId>A</PackageId><PackageId>B</PackageId></PropertyGroup>"), "Lib", true).ShouldBe("B");
    }

    [Fact]
    public void ADebugTwinIsOneTestOfAPropertyForTrueInAnyCaseQuoteAndSpacing()
    {
        string Twin(string condition) => $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><PackageId>A</PackageId></PropertyGroup><PropertyGroup Condition=\"{condition}\"><PackageID>A.Debug</PackageID></PropertyGroup></Project>";
        PackageReleases.TwinsOf(Twin("'$(DebugTwin)' == 'true'")).ShouldBe([("DebugTwin", "A.Debug")]);
        PackageReleases.TwinsOf(Twin("  '$(debugtwin)'=='TRUE' ")).ShouldBe([("debugtwin", "A.Debug")]);
        PackageReleases.TwinsOf(Twin("'$(DebugTwin)' == 'true' And '$(X)' == 'y'")).ShouldBeEmpty();
        PackageReleases.TwinsOf(Twin("'$(Configuration)' == 'Debug'")).ShouldBeEmpty();
        PackageReleases.TwinsOf("<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup Condition=\"'$(DebugTwin)' == 'true'\"><PackageId>A.Debug</PackageId></PropertyGroup></Project>").ShouldBeEmpty();
    }

    // #1958: pilot's own projects name DIR.Lib as <SiblingReference Include="SharpAstro.DIR" Repo="DIR.Lib" />, so "DIR.Lib" in quotes is no reference.
    [Fact]
    public async Task AConsumerThatNamesTheProducersIdOnlyAsASiblingReferenceRepoWaitsForNothing()
    {
        MakeRepoAReleaser();
        File.WriteAllText(Path.Combine(Consumer, "src", "App", "App.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><SiblingReference Include=\"Other.Id\" Repo=\"Drawboard.Core\" /></ItemGroup></Project>\n");
        Commit(Consumer, "names the producer only as a repo");
        _feed.Publish("Drawboard.Core", "1.2.5");
        var node = NewRig();
        await TwoConnectedFlights(node);

        await LandProducer(node);

        var consumer = Flight(node, "SDL2");
        consumer.PackageWaits.ShouldBeEmpty();
        consumer.State.ShouldNotBe(FlightState.Held);
    }

    [Fact]
    public async Task APackageNamedOnlyInACommentOrAPropertyOrAnotherElementIsNoReference()
    {
        MakeRepoAReleaser();
        File.WriteAllText(Path.Combine(Consumer, "src", "App", "App.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><!-- <PackageReference Include=\"Drawboard.Core\" /> --><PropertyGroup><Used>\"Drawboard.Core\"</Used></PropertyGroup>"
            + "<ItemGroup><Compile Include=\"Drawboard.Core\" /><PackageReference Include=\"Other.Id\" Version=\"Drawboard.Core\" /></ItemGroup></Project>\n");
        Commit(Consumer, "mentions it, references it not");
        _feed.Publish("Drawboard.Core", "1.2.5");
        var node = NewRig();
        await TwoConnectedFlights(node);

        await LandProducer(node);

        Flight(node, "SDL2").PackageWaits.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUpdateItemOrASemicolonListInAnyCaseIsAReference()
    {
        MakeRepoAReleaser();
        File.WriteAllText(Path.Combine(Consumer, "src", "App", "App.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><packagereference UPDATE=\"drawboard.core\" /></ItemGroup></Project>\n");
        Commit(Consumer, "updates it");
        _feed.Publish("Drawboard.Core", "1.2.5");
        var node = NewRig();
        await TwoConnectedFlights(node);

        await LandProducer(node);

        Flight(node, "SDL2").PackageWaits.ShouldHaveSingleItem().Id.ShouldBe("Drawboard.Core");
    }

    [Fact]
    public void ASemicolonListIsSplitAndTrimmedAndTheNameMatchedInAnyCase()
    {
        PackageReleases.ReferencesPackage("<Project><ItemGroup><PackageVersion Include=\" Other.Id ; drawboard.core \" /></ItemGroup></Project>", "Drawboard.Core").ShouldBeTrue();
        PackageReleases.ReferencesPackage("<Project><ItemGroup><SiblingReference Include=\"X\" Repo=\"Drawboard.Core\" /></ItemGroup></Project>", "Drawboard.Core").ShouldBeFalse();
        PackageReleases.ReferencesPackage("not xml \"Drawboard.Core\"", "Drawboard.Core").ShouldBeFalse();
    }

    // The issue's Done-when: DIR.Lib on line 12.5 (PackageID, a DebugTwin group, the twin's pack step), a consumer shaped as pilot.
    [Fact]
    public async Task ADirLibShapedProducerGivesAPilotShapedConsumerWaitsForBothSharpAstroIdsAndItFliesOnceBothAreUp()
    {
        MakeRepoAReleaser("12.5");
        Directory.CreateDirectory(Path.Combine(Repo, "src", "DIR.Lib"));
        File.WriteAllText(Path.Combine(Repo, "src", "DIR.Lib", "DIR.Lib.csproj"), $"<Project Sdk=\"Microsoft.NET.Sdk\">{DirLibMain}{DirLibTwin}</Project>\n");
        WriteWorkflow(Repo, PublishWorkflow.Replace("    - run: dotnet nuget push",
            "    - run: dotnet pack src/DIR.Lib/DIR.Lib.csproj -c Debug -p:DebugTwin=true -p:GeneratePackageOnBuild=false -o artifacts/debug-twin\n    - run: dotnet nuget push"));
        Commit(Repo, "DIR.Lib shaped");
        File.Delete(Path.Combine(Consumer, "src", "App", "App.csproj"));
        File.WriteAllText(Path.Combine(Consumer, "Directory.Packages.props"),
            "<Project><ItemGroup><PackageVersion Include=\"SharpAstro.DIR\" Version=\"12.4.1\" /><PackageVersion Include=\"SharpAstro.DIR.Debug\" Version=\"12.4.1\" /></ItemGroup></Project>\n");
        Directory.CreateDirectory(Path.Combine(Consumer, "src", "Pilot"));
        File.WriteAllText(Path.Combine(Consumer, "src", "Pilot", "Pilot.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><SiblingReference Include=\"SharpAstro.DIR\" Repo=\"DIR.Lib\" /></ItemGroup></Project>\n");
        Commit(Consumer, "pilot shaped");
        _feed.Publish("DIR.Lib", "11.140.14801");
        _feed.Publish("SharpAstro.DIR", "12.4.14000");
        _feed.Publish("SharpAstro.DIR.Debug", "12.4.14000");
        var node = NewRig();
        await TwoConnectedFlights(node);

        await LandProducer(node);

        var waiting = Flight(node, "SDL2");
        waiting.State.ShouldBe(FlightState.Held);
        waiting.PackageWaits.Select(w => (w.Id, w.Line)).Order().ShouldBe([("SharpAstro.DIR", "12.5"), ("SharpAstro.DIR.Debug", "12.5")]);
        waiting.PackageWaits.ShouldNotContain(w => w.Id == "DIR.Lib");

        _feed.Publish("SharpAstro.DIR", "12.5.15371");
        _feed.Publish("SharpAstro.DIR.Debug", "12.5.15371");
        _time.Advance(TimeSpan.FromMinutes(11));
        await node.Watch.LookAsync(Ct);

        var flying = Flight(node, "SDL2");
        flying.State.ShouldBe(FlightState.Flying);
        flying.PackageWaits.ShouldBeEmpty();
        flying.PackagePins.Select(p => (p.Id, p.Version)).Order().ShouldBe([("SharpAstro.DIR", "12.5.15371"), ("SharpAstro.DIR.Debug", "12.5.15371")]);
    }

    // PIL863: DIR.Lib's wait for 12.5 while nuget.org had only 11.140 of the id; its run succeeded and the wait was ended by hand at 27 min.
    [Fact]
    public async Task AWaitForAnIdNuGetHasOnlyInAnOlderLineRingsNoCardAt27MinutesAfterTheRunAndOneCardPastTheGrace()
    {
        MakeRepoAReleaser("12.5");
        _feed.Publish("Drawboard.Core", "11.140.14801");
        var node = NewRig();
        await TwoConnectedFlights(node);
        await LandProducer(node);
        var completed = Start.AddMinutes(1);
        _github.Runs[MergeCommit] = [RunOf("success", completed)];

        // 27 minutes after the run concluded: inside PublishGrace (30 min), no card.
        _time.Advance(completed.AddMinutes(27) - _time.GetUtcNow());
        await node.Watch.LookAsync(Ct);
        node.State.Cards().ShouldNotContain(c => c.Kind == PackageWatch.LateKind);

        // Past it, after the look backoff (1 min doubling to 10 min): exactly one card, saying nothing of the line is published.
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(11));
            await node.Watch.LookAsync(Ct);
        }
        var card = node.State.Cards().Where(c => c.Kind == PackageWatch.LateKind).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("concluded success");
        card.Detail.ShouldContain("latest published: none of 12.5");
    }

    [Fact]
    public void WhatEachPackStepSetsToTrueIsCarriedForItsProjects()
    {
        var steps = PublishShape.Packs("- run: dotnet pack src/DIR.Lib/DIR.Lib.csproj -c Debug -p:DebugTwin=true -p:GeneratePackageOnBuild=false -o x\n- run: dotnet pack src/Other/Other.csproj /p:A=1;Twin=True\n- run: dotnet pack src/Third/Third.csproj --property:DebugTwin=true");
        steps.Sets("src/DIR.Lib/DIR.Lib.csproj", "DebugTwin").ShouldBeTrue();
        steps.Sets("src/DIR.Lib/DIR.Lib.csproj", "GeneratePackageOnBuild").ShouldBeFalse();
        steps.Sets("src/Other/Other.csproj", "twin").ShouldBeTrue();
        steps.Sets("src/Other/Other.csproj", "DebugTwin").ShouldBeFalse();
        steps.Sets("src/Third/Third.csproj", "DebugTwin").ShouldBeTrue();
        steps.Sets("src/Unnamed/Unnamed.csproj", "DebugTwin").ShouldBeFalse();
    }
}
