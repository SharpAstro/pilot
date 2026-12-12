using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

public sealed class LiveSessionReposTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "live-repos-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string Main(string name, string? origin)
    {
        var folder = Path.Combine(_root, name);
        var git = Path.Combine(folder, ".git");
        Directory.CreateDirectory(git);
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(git, "config"), origin is null ? "[core]\n\tbare = false\n" : $"[remote \"origin\"]\n\turl = {origin}\n");
        return folder;
    }

    private string Linked(string main, string name)
    {
        var admin = Path.Combine(main, ".git", "worktrees", name);
        Directory.CreateDirectory(admin);
        File.WriteAllText(Path.Combine(admin, "HEAD"), "ref: refs/heads/x\n");
        File.WriteAllText(Path.Combine(admin, "commondir"), "../..\n");
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ".git"), "gitdir: " + admin + "\n");
        return folder;
    }

    private static SessionRow Row(string cwd, SessionState state = SessionState.Idle, SessionKind kind = SessionKind.Interactive,
        TimeSpan? age = null, bool gone = false)
    {
        var at = Now - (age ?? TimeSpan.FromMinutes(1));
        return new SessionRow
        {
            Id = cwd, SessionId = cwd, Name = "s", Kind = kind, Cwd = cwd, Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 1,
            State = state, SpendWeighted = 0, StartedAt = at, LastResponseAt = at, Gone = gone,
        };
    }

    [Fact]
    public void MainCheckoutAndLinkedWorktreeGiveTheRepoOnce()
    {
        var main = Main("pilot", "https://github.com/SharpAstro/pilot.git");
        var linked = Linked(main, "pil1");
        LiveSessionRepos.Of([Row(main), Row(Path.Combine(linked)), Row(Path.Combine(main, ".git"))], Now).ShouldBe(["SharpAstro/pilot"]);
    }

    [Fact]
    public void ACloneOutsideTheRepoRootsGivesItsOwnerAndName()
    {
        var clone = Main("elsewhere", "git@github.com:sebgod/claude-statusline.git");
        Directory.CreateDirectory(Path.Combine(clone, "sub"));
        LiveSessionRepos.Of([Row(Path.Combine(clone, "sub"))], Now).ShouldBe(["sebgod/claude-statusline"]);
    }

    [Fact]
    public void SessionsThatDoNotCountGiveNothing()
    {
        var main = Main("pilot", "https://github.com/SharpAstro/pilot.git");
        var old = TimeSpan.FromMinutes(16);
        LiveSessionRepos.Of(
        [
            Row(main, kind: SessionKind.Background),
            Row(main, gone: true),
            Row(main, state: SessionState.Ended),
            Row(main, state: SessionState.Failed),
            Row(main, age: old),
            Row(main, state: SessionState.Waiting, age: old),
        ], Now).ShouldBeEmpty();
    }

    [Fact]
    public void NoRepoAndNoGitHubOriginGiveNothing()
    {
        var plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);
        var other = Main("gitlab", "https://gitlab.com/a/b.git");
        var none = Main("noorigin", null);
        LiveSessionRepos.Of([Row(plain), Row(other), Row(none), Row(Path.Combine(_root, "missing"))], Now).ShouldBeEmpty();
    }

    [Fact]
    public void AWorkingSessionCountsWhateverItsTimes()
    {
        var main = Main("pilot", "https://github.com/SharpAstro/pilot.git");
        LiveSessionRepos.Of([Row(main, SessionState.Working, age: TimeSpan.FromDays(2))], Now).ShouldBe(["SharpAstro/pilot"]);
    }

    [Fact]
    public void ASessionAtTheEdgeOfTheWindowStillCounts()
    {
        var main = Main("pilot", "https://github.com/SharpAstro/pilot.git");
        LiveSessionRepos.Of([Row(main, age: LiveSessionRepos.Window)], Now).ShouldBe(["SharpAstro/pilot"]);
    }
}
