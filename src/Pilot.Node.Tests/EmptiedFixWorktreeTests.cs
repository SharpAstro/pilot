using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A fix worktree folder its removal left empty is no worktree (pilot #1564): git run in it answers for the clone around it, so the moved-head
/// check read the clone's head as the fixer's, rang a false head-moved card and saved a patch of the clone's own untracked files. The fixer here pushed
/// its own head, its worktree left the model and its folder was made again empty; the sweep must treat the folder as gone.
/// </summary>
public sealed class EmptiedFixWorktreeTests : PrFixTestsBase
{
    [Fact]
    public async Task AFixerThatPushedItsOwnHeadWhoseFolderWasEmptiedRaisesNoHeadMovedCardAndTouchesNothingOfTheClone()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        _state.PutSession(FixerSession(SessionState.Idle) with { LastResponseAt = DateTimeOffset.UtcNow.AddMinutes(-10) });
        var pushed = FixerPushes("the fix");

        // The removal took the worktree from git and could not take the folder (a process held it): what is left is an empty folder.
        (await _git.RunAsync(["worktree", "remove", "--force", FixWorktree], WidgetClone, Ct)).Ok.ShouldBeTrue();
        Directory.CreateDirectory(FixWorktree);
        File.WriteAllText(Path.Combine(WidgetClone, "bash.exe.stackdump"), "not the fixer's\n");
        var statusBefore = (await _git.RunAsync(["status", "--porcelain"], WidgetClone, Ct)).Output;
        var startedBefore = _workers.Started.Count;

        await _reviews.SweepAsync(Ct);

        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrReviews.FixHeadMovedKind);
        Directory.Exists(Path.Combine(_root, "data", "fix-patches")).ShouldBeFalse("no patch of the clone's tree is written");
        (await _git.RunAsync(["status", "--porcelain"], WidgetClone, Ct)).Output.ShouldBe(statusBefore);
        File.Exists(Path.Combine(WidgetClone, "bash.exe.stackdump")).ShouldBeTrue();
        Row.Head.ShouldBe(pushed);
        _workers.Started.Skip(startedBefore).ShouldContain(s => s.Name.Contains("-review"));
    }
}
