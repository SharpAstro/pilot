using Pilot.Node.Flights;

namespace Pilot.Node.Tests;

internal sealed partial class FakeGitHub
{
    /// <summary>What GitHub says of a branch in a folder that holds no repo: a commit that nobody made.</summary>
    public const string MadeUpTip = "ba5e000011112222333344445555666677778888";

    /// <summary>What GitHub says a branch is at (null: it does not say). Unset, the origin of the test's repo is asked, which stands for the one on GitHub.</summary>
    public Func<string, string?>? TipOf { get; set; }

    public async Task<string?> BranchTipAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        if (OnCall is { } onCall)
        {
            await onCall(nameof(BranchTipAsync));
        }
        if (TipOf is { } told)
        {
            return told(branch);
        }
        string[] asked = ["ls-remote", "origin", $"refs/heads/{branch}"];
        var run = FakeRepoGit.Owning(repoPath) is { } model ? model.Run(asked, repoPath)
            : Path.Exists(Path.Combine(repoPath, ".git")) ? await new GitCli().RunAsync(asked, repoPath, cancellationToken)
            : null;
        // A repo without the branch answers with nothing, and a folder that is no repo not at all.
        return run is not { Ok: true } ? MadeUpTip : run.Output.Split('\t')[0].Trim() is { Length: 40 } tip ? tip : null;
    }
}
