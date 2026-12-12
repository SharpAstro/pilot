using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1250: DesignStore's atomic write renamed its temp file over the target once, and Windows refused it with "Access to the path is
/// denied" while something held the target for a moment (a merge-queue run of PR #1245). Every atomic writer of the node replaces through
/// <see cref="AtomicFile.Replace"/>, which tries again within a deadline. A fake rename stands in for the held target.
/// </summary>
public sealed class AtomicFileTests
{
    [Fact]
    public void ARenameRefusedWhileTheTargetIsHeldIsTriedAgainUntilItGoes()
    {
        var tries = 0;
        AtomicFile.Replace("a.tmp", "a", (_, _) =>
        {
            if (++tries < 3)
            {
                throw tries == 1 ? new UnauthorizedAccessException("Access to the path is denied.") : new IOException("The process cannot access the file because it is being used by another process.");
            }
        });

        tries.ShouldBe(3);
    }

    [Fact]
    public void ARefusalThatOutlastsTheDeadlineIsThrown()
    {
        var tries = 0;

        Should.Throw<UnauthorizedAccessException>(() => AtomicFile.Replace("a.tmp", "a", (_, _) =>
        {
            tries++;
            throw new UnauthorizedAccessException("Access to the path is denied.");
        }, TimeSpan.FromMilliseconds(60)));

        tries.ShouldBeGreaterThan(1);
    }

    [Fact]
    public void AMissingSourceIsNoRefusalAndIsThrownAtOnce()
    {
        var tries = 0;

        Should.Throw<FileNotFoundException>(() => AtomicFile.Replace("a.tmp", "a", (_, _) =>
        {
            tries++;
            throw new FileNotFoundException("gone", "a.tmp");
        }));

        tries.ShouldBe(1);
    }

    [Fact]
    public void ARealReplacePutsTheNewTextInPlace()
    {
        var folder = Directory.CreateTempSubdirectory("p2af-").FullName;
        try
        {
            var target = Path.Combine(folder, "design.json");
            File.WriteAllText(target, "old");
            File.WriteAllText(target + ".tmp", "new");

            AtomicFile.Replace(target + ".tmp", target);

            File.ReadAllText(target).ShouldBe("new");
            File.Exists(target + ".tmp").ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
