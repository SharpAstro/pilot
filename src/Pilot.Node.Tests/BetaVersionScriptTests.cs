using System.Diagnostics;
using Pilot.Node.Flights;
using Pilot.Node.Updates;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>.github/beta-version.sh (pilot #1814): the beta of a release's own commit is numbered below the release, because only
/// release tags on commits before the one built count.</summary>
public sealed class BetaVersionScriptTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "p2bv-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_repo))
        {
            TestDirs.DeleteTree(_repo);
        }
    }

    private static string Root()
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

    private void Git(params string[] args) => HelperGit.Run(_repo, args);

    private void Init()
    {
        Directory.CreateDirectory(_repo);
        Git("init", "-q");
        Git("config", "user.name", "Test");
        Git("config", "user.email", "test@example.com");
        Git("config", "commit.gpgsign", "false");
    }

    private void Commit() => Git("commit", "-q", "--allow-empty", "-m", "c");

    private (int Code, string Output, string Error) Script(string majorMinor, string run)
    {
        var bash = OperatingSystem.IsWindows() ? GitBash.Resolve() : "bash";
        bash.ShouldNotBeNull("no bash was found on this machine, so the script cannot run");
        var script = Path.Combine(Root(), ".github", "beta-version.sh");
        var start = new ProcessStartInfo(bash) { WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, UseShellExecute = false };
        start.ArgumentList.Add(script.Replace('\\', '/'));
        start.ArgumentList.Add(majorMinor);
        start.ArgumentList.Add(run);
        using var process = TestEnvironment.Start(start).ShouldNotBeNull();
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        process.WaitForExit((int)HelperGit.WaitBudget.TotalMilliseconds).ShouldBeTrue("the script did not finish in time");
        return (process.ExitCode, output.Result.Trim(), error.Result);
    }

    private string Version()
    {
        var (code, output, error) = Script("2.2", "4100");
        code.ShouldBe(0, error);
        return output;
    }

    [Fact]
    [Trait("Category", "Slow")] // real git and bash in a scratch repo
    public void ATagOnHeadGivesTheTagItselfAsItsBetaBelowTheRelease()
    {
        Init();
        Commit();
        Git("tag", "v2.2.0");
        var version = Version();
        version.ShouldBe("2.2.0-beta.4100");
        (ReleaseVersions.Compare(version, "2.2.0") < 0).ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git and bash in a scratch repo
    public void ATagOnAnOlderCommitGivesTheNextPatch()
    {
        Init();
        Commit();
        Git("tag", "v2.2.0");
        Commit();
        Version().ShouldBe("2.2.1-beta.4100");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git and bash in a scratch repo
    public void TheHighestEarlierTagCountsEvenWithAnotherOnHead()
    {
        Init();
        Commit();
        Git("tag", "v2.2.0");
        Commit();
        Git("tag", "v2.2.1");
        Version().ShouldBe("2.2.1-beta.4100");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git and bash in a scratch repo
    public void ATagOnANewerCommitThanHeadDoesNotCount()
    {
        Init();
        Commit();
        Commit();
        Commit();
        Git("tag", "v2.2.0");
        // HEAD keeps a parent, and the tag sits on a descendant of HEAD, so only the --merged filter leaves it out.
        Git("checkout", "-q", "--detach", "HEAD~1");
        Version().ShouldBe("2.2.0-beta.4100");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git and bash in a scratch repo
    public void NoTagAndNoParentGiveZero()
    {
        Init();
        Commit();
        Version().ShouldBe("2.2.0-beta.4100");
        Commit();
        Version().ShouldBe("2.2.0-beta.4100");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git and bash in a scratch repo
    public void OtherMajorMinorAndNonPlainTagsAreIgnored()
    {
        Init();
        Commit();
        Git("tag", "v2.1.5");
        Git("tag", "v2.2.3-rc1");
        Commit();
        Version().ShouldBe("2.2.0-beta.4100");
    }

    [Theory]
    [InlineData("2", "4100")]
    [InlineData("2.2.1", "4100")]
    [InlineData("2.2", "x")]
    [InlineData("2.2", "")]
    [Trait("Category", "Slow")] // real git and bash in a scratch repo
    public void BadArgumentsExitNonZero(string majorMinor, string run)
    {
        Init();
        Commit();
        var (code, _, error) = Script(majorMinor, run);
        code.ShouldBe(2);
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void TheBetaPublishJobCallsTheScriptAndListsNoTags()
    {
        var yaml = File.ReadAllText(Path.Combine(Root(), ".github", "workflows", "dotnet.yml"));
        var start = yaml.IndexOf("  beta-publish:", StringComparison.Ordinal);
        start.ShouldBeGreaterThan(0);
        var end = yaml.IndexOf("\n  beta-release:", start, StringComparison.Ordinal);
        var job = yaml[start..end];
        job.ShouldContain(".github/beta-version.sh");
        job.ShouldNotContain("git tag --list");
    }
}
