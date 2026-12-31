using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The node holds a sibling clone for a job only when the job's build really reaches it from its own folder (PIL802,
/// 2026-11-07): a tianwen plane's ..\..\DIR.Lib lands inside .claude\worktrees, so it builds on the packages and holds
/// nothing, where the node held 20 clones for it and 19 jobs of every repo queued behind one build for up to 155 min.
/// </summary>
public sealed class SiblingReachTests : IDisposable
{
    private readonly string _org = Path.Combine(Path.GetTempPath(), "sibreach-" + Guid.NewGuid().ToString("N")[..8]);

    public SiblingReachTests()
    {
        Directory.CreateDirectory(Path.Combine(_org, "DIR.Lib", "src", "DIR.Lib"));
        File.WriteAllText(Path.Combine(_org, "DIR.Lib", "src", "DIR.Lib", "DIR.Lib.csproj"), "<Project />");
        Directory.CreateDirectory(Path.Combine(_org, "DIR.Lib", ".git"));
        // tianwen's shape: src/Directory.Build.props probes two levels up for each sibling.
        Repo(Path.Combine(_org, "tianwen"));
        Repo(Path.Combine(_org, "tianwen", ".claude", "worktrees", "tia1"));
    }

    private static void Repo(string at)
    {
        Directory.CreateDirectory(Path.Combine(at, ".git"));
        Directory.CreateDirectory(Path.Combine(at, "src"));
        File.WriteAllText(Path.Combine(at, "src", "Directory.Build.props"), """
            <Project>
              <PropertyGroup>
                <UseLocalDirLib Condition="'$(UseLocalDirLib)' == '' AND Exists('$(MSBuildThisFileDirectory)..\..\DIR.Lib\src\DIR.Lib\DIR.Lib.csproj')">true</UseLocalDirLib>
              </PropertyGroup>
            </Project>
            """);
    }

    [Fact]
    public void APlaneWhoseProbesLandInsideItsWorktreesFolderHoldsNoSibling()
    {
        var held = SiblingSet.Of("dotnet build src/TianWen.slnx -c Release", Path.Combine(_org, "tianwen", ".claude", "worktrees", "tia1"));

        held.ShouldBeEmpty();
    }

    [Fact]
    public void TheMainCloneWhoseProbeReachesTheSiblingStillHoldsIt()
    {
        var held = SiblingSet.Of("dotnet build src/TianWen.slnx -c Release", Path.Combine(_org, "tianwen"));

        held.ShouldContain(p => p.Equals(Path.Combine(_org, "DIR.Lib"), StringComparison.OrdinalIgnoreCase));
    }

    // pilot's shape: a project reaches the org root through SharpAstroRoot, 3 levels up from a main clone and 6 from a plane, the
    // latter only with UseLocalSiblings on (PIL802: a plane builds on the packages unless its flight is an exception).
    private string PilotPlane()
    {
        foreach (var at in new[] { Path.Combine(_org, "pilot"), Path.Combine(_org, "pilot", ".claude", "worktrees", "pil1") })
        {
            Directory.CreateDirectory(Path.Combine(at, ".git"));
            Directory.CreateDirectory(Path.Combine(at, "src", "Pilot.Ui"));
            File.WriteAllText(Path.Combine(at, "src", "Pilot.Ui", "Pilot.Ui.csproj"), """
                <Project>
                  <PropertyGroup>
                    <SharpAstroRoot Condition="'$(SharpAstroRoot)' == '' AND Exists('$(MSBuildThisFileDirectory)..\..\..\DIR.Lib')">$(MSBuildThisFileDirectory)..\..\..\</SharpAstroRoot>
                    <SharpAstroRoot Condition="'$(SharpAstroRoot)' == '' AND '$(UseLocalSiblings)' == 'true' AND Exists('$(MSBuildThisFileDirectory)..\..\..\..\..\..\DIR.Lib')">$(MSBuildThisFileDirectory)..\..\..\..\..\..\</SharpAstroRoot>
                    <UseLocalDirLib Condition="'$(UseLocalDirLib)' == '' AND '$(SharpAstroRoot)' != '' AND Exists('$(SharpAstroRoot)DIR.Lib\src\DIR.Lib\DIR.Lib.csproj')">true</UseLocalDirLib>
                  </PropertyGroup>
                </Project>
                """);
        }
        return Path.Combine(_org, "pilot", ".claude", "worktrees", "pil1");
    }

    private string DirLib => Path.Combine(_org, "DIR.Lib");

    [Fact]
    public void APilotPlaneBuildsOnThePackagesAndHoldsNoSibling()
    {
        SiblingSet.Of("dotnet build src/Pilot.slnx -c Release", PilotPlane()).ShouldBeEmpty();
    }

    [Fact]
    public void APilotPlaneOfASiblingSourceFlightHoldsTheCloneItsOptInProbeReaches()
    {
        var plane = PilotPlane();

        SiblingSet.Of("dotnet build src/Pilot.slnx -c Release", plane, siblingSource: true).ShouldContain(p => p.Equals(DirLib, StringComparison.OrdinalIgnoreCase));
        SiblingSet.Of("dotnet build src/Pilot.slnx -c Release -p:UseLocalSiblings=true", plane).ShouldContain(p => p.Equals(DirLib, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void UseLocalSiblingsFalseOnTheCommandHoldsNoSiblingEvenInTheMainClone()
    {
        PilotPlane();
        var main = Path.Combine(_org, "pilot");

        SiblingSet.Of("dotnet build src/Pilot.slnx -c Release", main).ShouldContain(p => p.Equals(DirLib, StringComparison.OrdinalIgnoreCase));
        SiblingSet.Of("dotnet build src/Pilot.slnx -c Release -p:UseLocalSiblings=false", main).ShouldNotContain(p => p.Equals(DirLib, StringComparison.OrdinalIgnoreCase));
        SiblingSet.Of("dotnet build src/Pilot.slnx -c Release -p:UseLocalSiblings=false", PilotPlane(), siblingSource: true).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("-p:UseLocalSiblings=true", true)]
    [InlineData("--property:Configuration=Release;UseLocalSiblings=false", false)]
    [InlineData("-property:uselocalsiblings=TRUE", true)]
    [InlineData("-p:UseLocalDirLib=true", null)]
    [InlineData("--no-build", null)]
    public void TheSwitchIsReadFromTheFlags(string flag, bool? expected)
    {
        SiblingSet.UseLocalSiblingsOf([flag]).ShouldBe(expected);
    }

    /// <summary>The sibling clones and the project files pilot takes from them, as the org root holds them.</summary>
    private static readonly (string Repo, string[] Projects)[] SiblingProjects =
    [
        ("AppShell", ["SharpAstro.AppShell"]),
        ("Codecs", ["SharpAstro.Png", "SharpAstro.Jpeg", "SharpAstro.Webp"]),
        ("Console.Lib", ["Console.Lib"]),
        ("DIR.Lib", ["DIR.Lib", "DIR.Lib.Html", "DIR.Lib.Testing"]),
        ("Firebase", ["SharpAstro.Firebase"]),
        ("LAN.Lib", ["LAN.Lib"]),
        ("Node.Lib", ["Node.Lib", "Node.Lib.Hosting"]),
        ("SdlVulkan.Renderer", ["SdlVulkan.Renderer"]),
    ];

    /// <summary>
    /// Pilot's own build files (src/Directory.Build.props and every src project), copied into a main clone and a plane under a
    /// temp org beside the eight sibling clones: the main clone reaches all eight, a plane none, and a plane of a sibling
    /// source flight all eight.
    /// </summary>
    [Fact]
    public void PilotsOwnBuildFilesReachTheSevenSiblingClonesFromTheMainCloneAndFromAPlaneOnlyWithSiblingSource()
    {
        var real = new DirectoryInfo(AppContext.BaseDirectory);
        while (real is not null && !File.Exists(Path.Combine(real.FullName, "src", "Pilot.slnx")))
        {
            real = real.Parent;
        }
        real.ShouldNotBeNull();
        var realSrc = Path.Combine(real.FullName, "src");

        var org = Path.Combine(_org, "realshape");
        var main = Path.Combine(org, "pilot");
        var plane = Path.Combine(main, ".claude", "worktrees", "pil9");
        foreach (var at in new[] { main, plane })
        {
            Directory.CreateDirectory(Path.Combine(at, ".git"));
            Directory.CreateDirectory(Path.Combine(at, "src"));
            File.Copy(Path.Combine(realSrc, "Directory.Build.props"), Path.Combine(at, "src", "Directory.Build.props"));
            foreach (var csproj in Directory.EnumerateFiles(realSrc, "*.csproj", SearchOption.AllDirectories)
                .Where(f => Path.GetRelativePath(realSrc, f).Split(Path.DirectorySeparatorChar).Length == 2))
            {
                var to = Path.Combine(at, "src", Path.GetRelativePath(realSrc, csproj));
                Directory.CreateDirectory(Path.GetDirectoryName(to).ShouldNotBeNull());
                File.Copy(csproj, to);
            }
        }

        var clones = new List<string>();
        foreach (var (repo, projects) in SiblingProjects)
        {
            var clone = Path.Combine(org, repo);
            clones.Add(clone);
            Directory.CreateDirectory(Path.Combine(clone, ".git"));
            foreach (var id in projects)
            {
                Directory.CreateDirectory(Path.Combine(clone, "src", id));
                File.WriteAllText(Path.Combine(clone, "src", id, id + ".csproj"), "<Project />");
            }
        }

        const string Build = "dotnet build src/Pilot.slnx -c Release";
        var all = clones.Order(StringComparer.OrdinalIgnoreCase).ToList();
        // The checkout itself is held too (the main clone, for a plane of it): the test asks about the eight siblings.
        List<string> Siblings(IEnumerable<string> held) => held.Where(p => !p.Equals(main, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        Siblings(SiblingSet.Of(Build, main)).ShouldBe(all);
        SiblingSet.Of(Build, plane).ShouldBeEmpty();
        Siblings(SiblingSet.Of(Build, plane, siblingSource: true)).ShouldBe(all);
    }

    /// <summary>
    /// The one SharpAstroRoot probe lives in src/Directory.Build.props, its plane (5 levels up) probe is opt-in, and no project
    /// under src carries a SharpAstroRoot or a UseLocal property of its own.
    /// </summary>
    [Fact]
    [Trait("Category", "Invariant")]
    public void TheOnePlaneProbeIsInDirectoryBuildPropsAsksForUseLocalSiblingsAndNoProjectHasItsOwn()
    {
        var src = new DirectoryInfo(AppContext.BaseDirectory);
        while (src is not null && !File.Exists(Path.Combine(src.FullName, "src", "Pilot.slnx")))
        {
            src = src.Parent;
        }
        src.ShouldNotBeNull();
        var srcDir = Path.Combine(src.FullName, "src");
        var props = File.ReadAllLines(Path.Combine(srcDir, "Directory.Build.props")).Select(l => l.Trim()).ToList();

        var plane = props.Where(l => l.StartsWith("<SharpAstroRoot", StringComparison.Ordinal) && l.Contains(@"..\..\..\..\..\", StringComparison.Ordinal)).ToList();
        plane.Count.ShouldBe(1);
        plane[0].ShouldContain("'$(UseLocalSiblings)' == 'true'");
        plane[0].ShouldContain("Exists(");

        var own = Directory.EnumerateFiles(srcDir, "*.csproj", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => File.ReadLines(f).Any(l => l.TrimStart().StartsWith("<SharpAstroRoot", StringComparison.Ordinal)
                || l.TrimStart().StartsWith("<UseLocal", StringComparison.Ordinal)))
            .Select(Path.GetFileName)
            .ToList();
        own.ShouldBeEmpty();
    }

    private static string RealSrc()
    {
        var src = new DirectoryInfo(AppContext.BaseDirectory);
        while (src is not null && !File.Exists(Path.Combine(src.FullName, "src", "Pilot.slnx")))
        {
            src = src.Parent;
        }
        src.ShouldNotBeNull();
        return Path.Combine(src.FullName, "src");
    }

    private static List<string> SrcProjects(string srcDir) =>
        Directory.EnumerateFiles(srcDir, "*.csproj", SearchOption.AllDirectories)
            .Where(f => Path.GetRelativePath(srcDir, f).Split(Path.DirectorySeparatorChar).Length == 2)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The switch and the references agree by construction: every SiblingReference in src's projects (Repo and Project defaults
    /// applied, as src/Directory.Build.targets does) resolves to a project the UseLocalSiblings Exists() list in
    /// src/Directory.Build.props names, and every project it names is taken by some SiblingReference. So the node, which reads
    /// that list, holds every clone a build reaches. No project writes a SharpAstroRoot ProjectReference by hand.
    /// </summary>
    [Fact]
    [Trait("Category", "Invariant")]
    public void EverySiblingReferenceIsInTheUseLocalSiblingsListAndEveryListedProjectIsReferenced()
    {
        var srcDir = RealSrc();
        var props = File.ReadAllText(Path.Combine(srcDir, "Directory.Build.props"));
        var switchAt = props.IndexOf("<UseLocalSiblings ", StringComparison.Ordinal);
        switchAt.ShouldBeGreaterThanOrEqualTo(0);
        var switchEnd = props.IndexOf("</UseLocalSiblings>", switchAt, StringComparison.Ordinal);
        switchEnd.ShouldBeGreaterThan(switchAt);
        var listed = System.Text.RegularExpressions.Regex.Matches(props[switchAt..switchEnd], @"Exists\('\$\(SharpAstroRoot\)([^']+\.csproj)'\)")
            .Select(m => m.Groups[1].Value.Replace('/', '\\'))
            .Where(p => p.Contains('\\'))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        listed.ShouldNotBeEmpty();

        var referenced = new List<string>();
        var byHand = new List<string>();
        foreach (var csproj in SrcProjects(srcDir))
        {
            var xml = System.Xml.Linq.XDocument.Load(csproj);
            foreach (var item in xml.Descendants("SiblingReference"))
            {
                var id = item.Attribute("Include")?.Value;
                id.ShouldNotBeNullOrWhiteSpace($"{Path.GetFileName(csproj)}: a SiblingReference without an Include");
                var repo = item.Attribute("Repo")?.Value is { Length: > 0 } r ? r : id;
                var project = item.Attribute("Project")?.Value is { Length: > 0 } p ? p : $@"{repo}\src\{id}\{id}.csproj";
                referenced.Add(project);
            }
            byHand.AddRange(xml.Descendants("ProjectReference")
                .Where(i => i.Attribute("Include")?.Value.Contains("SharpAstroRoot", StringComparison.Ordinal) == true)
                .Select(_ => Path.GetFileName(csproj)));
        }

        byHand.ShouldBeEmpty("a SharpAstroRoot ProjectReference written by hand: name the sibling as a SiblingReference");
        referenced.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList().ShouldBe(listed);
    }

    /// <summary>
    /// The .Debug twins are swapped in by a program or a test project, never by a library: only a project that is an executable
    /// (OutputType Exe or WinExe) or a test project sets SiblingDebugTwinIds, and no project names a .Debug package itself, since
    /// src/Directory.Build.targets adds them.
    /// </summary>
    [Fact]
    [Trait("Category", "Invariant")]
    public void OnlyAProgramOrATestProjectSetsSiblingDebugTwinIdsAndNoProjectNamesADebugPackage()
    {
        var srcDir = RealSrc();
        var libraries = new List<string>();
        var named = new List<string>();
        foreach (var csproj in SrcProjects(srcDir))
        {
            var xml = System.Xml.Linq.XDocument.Load(csproj);
            var name = Path.GetFileName(csproj);
            if (xml.Descendants("SiblingDebugTwinIds").Any())
            {
                var outputType = xml.Descendants("OutputType").Select(e => e.Value.Trim()).FirstOrDefault();
                var isProgram = outputType is "Exe" or "WinExe";
                var isTest = xml.Descendants("IsTestProject").Any(e => e.Value.Trim() == "true");
                if (!isProgram && !isTest)
                {
                    libraries.Add(name);
                }
            }
            named.AddRange(xml.Descendants().Where(e => e.Name.LocalName is "PackageReference" or "SiblingReference")
                .Where(e => e.Attribute("Include")?.Value.EndsWith(".Debug", StringComparison.Ordinal) == true)
                .Select(_ => name));
        }

        libraries.ShouldBeEmpty("a library sets SiblingDebugTwinIds: twins go only in programs and test projects");
        named.ShouldBeEmpty("a project names a .Debug package itself: list the plain id in SiblingDebugTwinIds");
    }

    public void Dispose()
    {
        try
        {
            TestDirs.DeleteTree(_org);
        }
        catch (IOException)
        {
        }
    }
}
