using System.Text;
using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The search rule for Claude Code's own tools (#2256): Grep, Glob and Read, on fake places and fake file attributes.</summary>
public sealed class SearchToolTests
{
    private const string Repo = "C:/Users/owner/source/repos/app";

    private static string Input(string tool, string cwd, string? path = null, string? pattern = null, string? file = null)
    {
        var input = new JsonObject();
        foreach (var (name, value) in new[] { ("path", path), ("pattern", pattern), ("file_path", file) })
        {
            if (value is not null)
            {
                input[name] = value;
            }
        }
        return new JsonObject { ["tool_name"] = tool, ["tool_input"] = input, ["cwd"] = cwd }.ToJsonString();
    }

    private static string? Decide(string input, SearchPlaces? places = null) =>
        MergeGuard.Decide(input, (_, _) => throw new InvalidOperationException("git was asked"), isNodeSession: () => throw new InvalidOperationException("the roster was asked"), places: places ?? FakePlaces.Windows);

    private static string? Grep(string? path, string cwd = Repo) => Decide(Input("Grep", cwd, path, "needle"));

    private static string? Glob(string pattern, string? path = null, string cwd = Repo) => Decide(Input("Glob", cwd, path, pattern));

    private static string? Read(string file, string cwd = Repo) => Decide(Input("Read", cwd, file: file));

    private static void Refused(string? reason, string says)
    {
        reason.ShouldNotBeNull().ShouldContain(says);
        reason.ShouldNotContain(MergeGuard.NothingRan);
    }

    [Theory]
    [InlineData(@"C:\", "a drive's root")]
    [InlineData("/d", "a drive's root")]
    [InlineData(@"C:\Users\owner", "your home folder")]
    [InlineData(@"C:\Users", "the folder of all home folders")]
    [InlineData(@"C:\Users\owner\OneDrive", "a OneDrive folder")]
    public void AGrepOrGlobThatStartsTooWideIsRefused(string start, string kind)
    {
        foreach (var reason in new[] { Grep(start), Glob("**/*.cs", start), Grep(null, cwd: start), Glob("*.cs", cwd: start) })
        {
            Refused(reason, kind);
            reason.ShouldNotBeNull().ShouldContain("a search that wide");
            reason.ShouldContain("ask the person");
        }
    }

    [Theory]
    [InlineData("~")]
    [InlineData("$HOME")]
    [InlineData("../../..")]
    public void APathAsWrittenIsReadFromTheSessionsFolder(string path)
    {
        Refused(Grep(path), "your home folder");
        Refused(Glob("*.cs", path), "your home folder");
    }

    [Theory]
    [InlineData(@"C:\*.txt")]
    [InlineData("C:/Users/owner/**/*.cr3")]
    [InlineData("C:/Users/owner/*/a.cs")]
    [InlineData("C:/Users/owner/{source,Pictures}/*.cs")]
    [InlineData("C:/Users/owner/notes.txt")]
    [InlineData("/c/Users/**/*.cs")]
    public void AnAbsolutePatternStartsAtItsOwnFolders(string pattern) => Refused(Glob(pattern), "a search that wide");

    [Theory]
    [InlineData(@"C:\Users\owner\OneDrive\notes")]
    [InlineData(@"C:\Users\owner\OneDrive\notes\a.txt")]
    [InlineData(@"D:\Cloud\Work\notes")]
    [InlineData("~/OneDrive/notes")]
    public void AGrepAnywhereUnderOneDriveIsRefused(string path)
    {
        Refused(Grep(path), "online only");
        Refused(Grep(null, cwd: path), "List the names with Glob");
    }

    [Theory]
    [InlineData("**/*")]
    [InlineData("*")]
    [InlineData("*.*")]
    [InlineData("**/*.{cr3,*}")]
    [InlineData("2026/**")]
    public void AGlobUnderOneDriveNamesAnExtension(string pattern)
    {
        Refused(Glob(pattern, "~/OneDrive/Photos"), "without naming a file extension");
        Refused(Glob(pattern, cwd: "C:/Users/owner/OneDrive/Photos"), "as `path`");
        Refused(Glob("C:/Users/owner/OneDrive/Photos/" + pattern), "without naming a file extension");
    }

    [Theory]
    [InlineData("**/*.cr3")]
    [InlineData("*.{cr3,jpg}")]
    [InlineData("**/*.{cr3,jpg}")]
    public void AGlobUnderOneDriveWithAnExtensionPasses(string pattern)
    {
        Glob(pattern, "~/OneDrive/Photos").ShouldBeNull();
        Glob("C:/Users/owner/OneDrive/Photos/" + pattern).ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("src")]
    [InlineData(Repo)]
    [InlineData("~/Pictures")]
    [InlineData(@"C:\Users\owner\Documents\notes")]
    public void InARepoOrANamedSubfolderOfHomeBothPass(string? path)
    {
        Grep(path).ShouldBeNull();
        Glob("**/*", path).ShouldBeNull();
    }

    [Theory]
    [InlineData(@"C:\Users\owner\OneDrive\online.cr3")]
    [InlineData("C:/data/online.bin")]
    [InlineData("~/online.txt")]
    public void AReadOfAFileThatIsOnlineOnlyIsRefused(string file)
    {
        var reason = Read(file);
        Refused(reason, "is online only");
        reason.ShouldNotBeNull().ShouldContain("would download it");
        reason.ShouldContain("Always keep on this device");
    }

    [Theory]
    [InlineData(@"C:\Users\owner\OneDrive\kept.cr3")]
    [InlineData("src/a.cs")]
    [InlineData("C:/data/offline.bin")]
    [InlineData(@"C:\Users\owner\OneDrive\unreadable.cr3")]
    [InlineData(@"\\server\share\online.bin")]
    public void AReadOfAnyOtherFilePasses(string file) => Read(file).ShouldBeNull();

    [Fact]
    public void ARelativeFileIsAskedAboutInTheSessionsFolder()
    {
        var asked = new List<string>();
        var places = FakePlaces.Windows with { Attributes = path => { asked.Add(path); return null; } };
        Decide(Input("Read", Repo, file: "src/a.cs"), places).ShouldBeNull();
        Decide(Input("Read", Repo, file: @"\\server\share\a.cs"), places).ShouldBeNull();
        asked.ShouldBe([@"C:\Users\owner\source\repos\app\src\a.cs"]);
    }

    [Theory]
    [InlineData("Grep", "/home/owner", null)]
    [InlineData("Glob", null, "/home/**/*.cs")]
    [InlineData("Read", null, "/home/owner/online.txt")]
    public async Task TheHooksOwnRunRefusesAPersonsSession(string tool, string? path, string? other)
    {
        var input = Input(tool, "/home/owner/app", path, tool == "Read" ? null : other ?? "needle", tool == "Read" ? other : null);
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(input));
        var stdout = new StringWriter();

        (await MergeGuard.RunAsync(stdin, stdout, (_, _) => null, roster: "no-such-roster.json", places: FakePlaces.Linux)).ShouldBe(0);

        JsonNode.Parse(stdout.ToString())?["hookSpecificOutput"]?["permissionDecision"]?.GetValue<string>().ShouldBe("deny");
    }

    [Fact]
    public void WithoutPlacesThereIsNoRuleAndAnotherToolIsNoneOfIts()
    {
        MergeGuard.Decide(Input("Grep", Repo, "~", "x"), (_, _) => null).ShouldBeNull();
        Decide(Input("Write", Repo, file: "C:/data/online.bin")).ShouldBeNull();
    }

    [Theory]
    [InlineData("Grep")]
    [InlineData("Glob")]
    [InlineData("Read")]
    public void TheseCallsLeaveNoShellLine(string tool) => MergeGuard.ShellCall(Input(tool, Repo, "~", "x", "a")).ShouldBeNull();
}
