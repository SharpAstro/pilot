using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A git run in a folder under <c>.claude/worktrees</c> that has no .git of its own fails instead of answering for the repo above it (pilot #1564).
/// </summary>
[Trait("Category", "Slow")] // starts real git
public sealed class GitCliCeilingTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _repo = Directory.CreateTempSubdirectory("p2c-").FullName;
    private readonly GitCli _git = new();

    public void Dispose()
    {
        // Git writes its objects read-only, which a recursive delete cannot remove on Windows.
        foreach (var file in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
        Directory.Delete(_repo, recursive: true);
    }

    private async Task Commit()
    {
        (await _git.RunAsync(["init", "-q", "-b", "main"], _repo, Ct)).Ok.ShouldBeTrue();
        (await _git.RunAsync(["-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "--allow-empty", "-m", "first"], _repo, Ct)).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task AnEmptiedFolderUnderTheWorktreesFolderFailsAndARealWorktreeThereAnswers()
    {
        await Commit();
        var emptied = Path.Combine(_repo, ".claude", "worktrees", "x");
        Directory.CreateDirectory(emptied);

        (await _git.RunAsync(["rev-parse", "HEAD"], emptied, Ct)).Ok.ShouldBeFalse();

        Directory.Delete(emptied);
        (await _git.RunAsync(["worktree", "add", "-q", "-b", "flight/x", emptied], _repo, Ct)).Ok.ShouldBeTrue();
        (await _git.RunAsync(["rev-parse", "HEAD"], emptied, Ct)).Ok.ShouldBeTrue();
    }
}
