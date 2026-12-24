using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// No picture is committed under <c>docs</c>: before and after captures had made 40 MB of the repo by 2026-12-24, in every clone's history for good, while the PRs
/// they were for did not even show them. A flight's captures are attached to its PR by the node (<c>PrCaptures</c>), a hand PR's by <c>gh pr edit --attach</c>.
/// The designs' own files (<c>docs/designs</c>) stay: other nodes read a design from them.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed class NoCommittedPicturesTests
{
    private static readonly HashSet<string> Pictures = new([".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp"], StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void NoPictureIsKeptUnderDocs()
    {
        var root = PathFolder.Of(CardKindTests.Src.Value);
        var docs = Path.Combine(root, "docs");
        var designs = Path.Combine(docs, "designs") + Path.DirectorySeparatorChar;

        Directory.EnumerateFiles(docs, "*", SearchOption.AllDirectories)
            .Where(f => Pictures.Contains(Path.GetExtension(f)) && !f.StartsWith(designs, StringComparison.OrdinalIgnoreCase))
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .ShouldBeEmpty("a picture is never committed: record it on the leg (pilot artifact <path> <title>), which the node shows in the PR, or attach it to a hand PR (gh pr edit <n> --attach <file>)");
    }
}
